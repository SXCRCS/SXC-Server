using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 车辆冻结与等待标记（只在循环线程上调用）：
/// ① 两种独立冻结：下发结果未知（EnterDispatchUnknown / ClearDispatchUnknown）、落库待对账（EnterPersistFault / ClearPersistFault）；
/// ② 同步落库统一处置 TryPersistSync 与异步写失败补写 ServiceAsyncWriteFaults；
/// ③ 段许可等待记账：挂起 SetHold、待重评估 EnterPendingReeval / ClearPendingReeval（两套记账互斥）。
/// 只依赖内核 IO、日志、拍号与共享场地状态，不回调任何上层领域服务。
/// </summary>
internal sealed class VehicleFlags(RuntimeContext ctx)
{
    private readonly KernelConfig _cfg = ctx.Cfg;
    private readonly Dictionary<int, VehicleRuntime> _vehicles = ctx.Vehicles;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly KernelIo _io = ctx.Io;
    private readonly KernelJournal _journal = ctx.Journal;

    /// <summary>进入"下发结果未知"冻结：新增许可冻结（已获许可不撤销），从下一个重发周期起按同一路线号重发</summary>
    public void EnterDispatchUnknown(VehicleRuntime v, Exception ex) {
        int now = _ticks.Now;
        v.FreezeDispatch(now, now + _cfg.DispatchRetryIntervalTicks);   // 独立冻结原因（不被落库待对账覆盖）
        ClearPendingReeval(v);
        _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 路线 {v.Route!.RouteId} 下发抛异常、结果未知：{ex.Message}。不回滚，保留新路线与已获许可，冻结新增许可，按同一路线号重发");
    }

    /// <summary>进入"落库待对账"冻结。staleRouteId = 库里可能残留、内存里已不存在的新路线号，对账时删除</summary>
    public void EnterPersistFault(VehicleRuntime v, string? staleRouteId, Exception ex, string? what = null) {
        v.FreezePersist(_ticks.Now + _cfg.PersistRetryIntervalTicks, staleRouteId);   // 独立冻结原因（下发结果未知若同时成立，同号重发义务保留）
        ClearPendingReeval(v);
        _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} {(what != null ? $"{what}落库失败" : "落库补偿也失败")}：{ex.Message}。库里状态未知，冻结新增许可，每 {_cfg.PersistRetryIntervalTicks} 拍重写对账，成功才解冻");
    }

    /// <summary>
    /// 解除"下发结果未知"冻结（同号重发义务随之解除），场地变化版本号加一，让排队的请求与待重评估的许可重新判。
    /// 只清这一种，落库待对账另由 ClearPersistFault 清。msg 为空不告警（路线结束时静默清）
    /// </summary>
    public void ClearDispatchUnknown(VehicleRuntime v, string? msg) {
        if (!v.DispatchUnknown) return;
        v.UnfreezeDispatch();
        _state.ChangeVersion++;
        if (msg != null) _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {msg}");
    }

    /// <summary>解除"落库待对账"冻结（整组重写成功后）。不动下发结果未知（同号重发义务保留）</summary>
    public void ClearPersistFault(VehicleRuntime v, string msg) {
        v.UnfreezePersist();
        _state.ChangeVersion++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {msg}，解除落库待对账冻结");
    }

    /// <summary>
    /// 同步落库统一处置——成功返回 true；抛异常不向上抛，进 PersistFault 冻结（停新增许可与新提交），
    /// 由 ServiceFreezes 按拍整组重写对账；记审计 PersistWriteFailed。staleRouteId = 库里残留、对账时要删除的路线号
    /// </summary>
    public async Task<bool> TryPersistSyncAsync(VehicleRuntime v, Func<Task> write, string what, string? staleRouteId = null) {
        try {
            // 这台车的对账重写还卡在库里：再写多半也是等到超时，拖住全场。当作没写成，那次有了结果再整行重写
            if (v.Rewrite is { Work.IsCompleted: false }) throw new TimeoutException("这台车上一次写库还没有结果");
            await write().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) {
            EnterPersistFault(v, staleRouteId, ex, what);
            _journal.Audit((seq, tick, utc) => new PersistWriteFailed(seq, tick, utc, v.RmsId, what, true, ex.Message, "PersistFault 冻结，按拍整组重写对账"));
            return false;
        }
    }

    /// <summary>
    /// 写者线程里取空异步写失败队列（按车去重）：告警 + 审计 + 同步补写整行；补写再失败进 PersistFault
    /// </summary>
    public async Task ServiceAsyncWriteFaultsAsync() {
        if (_io.AsyncWriteFaults.IsEmpty) return;
        var seen = new HashSet<int>();
        while (_io.AsyncWriteFaults.TryDequeue(out var f)) {
            if (!seen.Add(f.RmsId)) continue;
            if (!_vehicles.TryGetValue(f.RmsId, out var v)) {
                // 不属于某辆车的异步写（如租约释放墓碑，rmsId = -1）失败：只告警，不补写位置组——释放墓碑丢了重启重扫会补齐
                _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, null, f.RmsId == RequestTracker.LedgerWriteRms
                    ? $"异步落库失败（{f.What}：{f.Error}），重启后该请求按库里的旧状态恢复（同号重发会重新对账）"   // 请求账本行
                    : $"异步落库失败（{f.What}：{f.Error}），库里占用偏大（安全），重启重扫补齐");
                continue;
            }
            _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                  $"车{v.RmsId} 异步落库失败（{f.What}：{f.Error}），库里占用偏大（安全），现同步补写当前位置组");
            _journal.Audit((seq, tick, utc) => new PersistWriteFailed(seq, tick, utc, v.RmsId, f.What, false, f.Error, "同步补写"));
            await TryPersistSyncAsync(v, () => _io.SaveProgressAsync(v, sync: true), "异步写补写").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 记录 / 清除挂起（唯一写 HoldBlocker 的地方）。b = null 表示清除；
    /// 记挂起时同时退出待重评估（两套记账互斥）。
    /// </summary>
    public void SetHold(VehicleRuntime v, PermitBlocker? b) {
        if (b == null) { v.HoldBlocker = null; return; }
        ClearPendingReeval(v);
        v.HoldBlocker = b;
    }

    /// <summary>
    /// 进待重评估：清挂起（没有"谁挡我"，不能进等待图、不能设挂起计时），置标记；
    /// 已在清单里时保留进入时刻（超时从第一次进入算），只更新细分原因。
    /// </summary>
    public void EnterPendingReeval(VehicleRuntime v, DeferCause cause) {
        SetHold(v, null);
        if (!v.PendingReeval) {
            v.PendingReeval = true;
            v.PendingSinceTick = _ticks.Now;
            v.PendingAlarmTick = _ticks.Now;
        }
        v.PendingCause = cause;
    }

    /// <summary>出待重评估：签发成功 / 路线结束 / 取消 / 离线 / 故障 / 维护 / 新路线下发时调用</summary>
    public static void ClearPendingReeval(VehicleRuntime v) { v.PendingReeval = false; v.PendingCause = DeferCause.None; }
}
