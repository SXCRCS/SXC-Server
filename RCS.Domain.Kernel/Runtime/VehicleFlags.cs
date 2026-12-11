using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 车辆冻结与等待标记（只在循环线程上调用）：
/// ① 两种独立冻结（编排层 #3 / #15，E-11）：下发结果未知（EnterDispatchUnknown / ClearDispatchUnknown）、落库待对账（EnterPersistFault / ClearPersistFault）；
/// ② 同步落库统一处置 TryPersistSync 与异步写失败补写 ServiceAsyncWriteFaults（§8.4 S4 / S5）；
/// ③ 段许可等待记账（§8.9）：挂起 SetHold、待重评估 EnterPendingReeval / ClearPendingReeval（两套记账互斥）。
/// 只依赖内核 IO、日志、拍号与共享场地状态，不回调任何上层领域服务。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 4 步）自 SiteRuntime、SiteRuntime.Occupancy、SiteRuntime.Permit 抽出，方法体原样搬移，逻辑不变。
/// </summary>
internal sealed class VehicleFlags
{
    private readonly KernelConfig _cfg;
    private readonly Dictionary<int, VehicleRuntime> _vehicles;
    private readonly SiteState _state;
    private readonly SiteTicks _ticks;
    private readonly KernelIo _io;
    private readonly KernelJournal _journal;

    public VehicleFlags(RuntimeContext ctx)
    {
        _cfg = ctx.Cfg;
        _vehicles = ctx.Vehicles;
        _state = ctx.State;
        _ticks = ctx.Ticks;
        _io = ctx.Io;
        _journal = ctx.Journal;
    }

    /// <summary>yzc: 编排层 #3：进入"下发结果未知"冻结：新增许可冻结（已获许可不撤销），从下一个重发周期起按同一路线号重发</summary>
    public void EnterDispatchUnknown(VehicleRuntime v, Exception ex) {
        int now = _ticks.Now;
        v.DispatchUnknown = true;   // yzc: 【章节10-Shk-指令与任务状态机】E-11：独立冻结原因（不被落库待对账覆盖）
        v.DispatchUnknownSinceTick = now;
        v.DispatchRetryTick = now + _cfg.DispatchRetryIntervalTicks;
        ClearPendingReeval(v);
        _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 路线 {v.Route!.RouteId} 下发抛异常、结果未知：{ex.Message}。不回滚，保留新路线与已获许可，冻结新增许可，按同一路线号重发");
    }

    /// <summary>yzc: 编排层 #15：进入"落库待对账"冻结。staleRouteId = 库里可能残留、内存里已不存在的新路线号，对账时删除</summary>
    public void EnterPersistFault(VehicleRuntime v, string? staleRouteId, Exception ex, string? what = null) {   // yzc: 【章节8.4-Shk-执行期占用】S4：增加 what（写的是什么），告警文案带上
        int now = _ticks.Now;
        v.PersistFaulted = true;   // yzc: 【章节10-Shk-指令与任务状态机】E-11：独立冻结原因（下发结果未知若同时成立，同号重发义务保留）
        v.PersistFaultSinceTick = now;
        v.PersistRetryTick = now + _cfg.PersistRetryIntervalTicks;
        v.PersistStaleRouteId = staleRouteId ?? v.PersistStaleRouteId;   // yzc: E-11：对账前再次失败且没有新残留号时，保留原残留号（不丢待删记录）
        ClearPendingReeval(v);
        _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId,
              what != null
                  ? $"车{v.RmsId} {what}落库失败：{ex.Message}。库里状态未知，冻结新增许可，每 {_cfg.PersistRetryIntervalTicks} 拍重写对账，成功才解冻"
                  : $"车{v.RmsId} 落库补偿也失败：{ex.Message}。库里状态未知，冻结新增许可，每 {_cfg.PersistRetryIntervalTicks} 拍重写对账，成功才解冻");
    }

    /// <summary>yzc: 编排层 #3：解除"下发结果未知"冻结；场地变化版本号加一，让排队的请求与待重评估的许可重新判。
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11：两种冻结独立解除，这里只清下发结果未知（落库待对账另由 ClearPersistFault 清）</summary>
    public void ClearDispatchUnknown(VehicleRuntime v, string msg) {
        if (!v.DispatchUnknown) return;
        v.DispatchUnknown = false;
        _state.ChangeVersion++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {msg}，解除下发结果未知冻结");
    }

    /// <summary>yzc: 编排层 #15：解除"落库待对账"冻结（整组重写成功后）。【章节10-Shk-指令与任务状态机】E-11：不动下发结果未知（同号重发义务保留）</summary>
    public void ClearPersistFault(VehicleRuntime v, string msg) {
        v.PersistFaulted = false; v.PersistStaleRouteId = null;
        _state.ChangeVersion++;
        _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {msg}，解除落库待对账冻结");
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】S4：同步落库统一处置——成功返回 true；抛异常不向上抛，进 PersistFault 冻结（停新增许可与新提交），
    /// yzc: 由 ServiceFreezes 按拍整组重写对账；记审计 PersistWriteFailed。staleRouteId = 库里残留、对账时要删除的路线号
    /// </summary>
    public async Task<bool> TryPersistSyncAsync(VehicleRuntime v, Func<Task> write, string what, string? staleRouteId = null) {
        try { await write().ConfigureAwait(false); return true; }
        catch (Exception ex) {
            EnterPersistFault(v, staleRouteId, ex, what);
            _journal.Audit((seq, tick, utc) => new PersistWriteFailed(seq, tick, utc, v.RmsId, what, true, ex.Message, "PersistFault 冻结，按拍整组重写对账"));
            return false;
        }
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】S5：写者线程里取空异步写失败队列（按车去重）：告警 + 审计 + 同步补写当前位置组与附加冻结格；补写再失败进 PersistFault
    /// </summary>
    public async Task ServiceAsyncWriteFaultsAsync() {
        if (_io.AsyncWriteFaults.IsEmpty) return;
        var seen = new HashSet<int>();
        while (_io.AsyncWriteFaults.TryDequeue(out var f)) {
            if (!seen.Add(f.RmsId)) continue;
            if (!_vehicles.TryGetValue(f.RmsId, out var v)) {
                // shk：不属于某辆车的异步写（如租约释放墓碑，rmsId = -1）失败：只告警，不补写位置组——释放墓碑丢了重启重扫会补齐【迁移方案§5-C-2】
                _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, null, f.RmsId == RequestTracker.LedgerWriteRms
                    ? $"异步落库失败（{f.What}：{f.Error}），重启后该请求按库里的旧状态恢复（同号重发会重新对账）"   // shk：【P0-A】请求账本行
                    : $"异步落库失败（{f.What}：{f.Error}），库里占用偏大（安全），重启重扫补齐");
                continue;
            }
            _journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                  $"车{v.RmsId} 异步落库失败（{f.What}：{f.Error}），库里占用偏大（安全），现同步补写当前位置组");
            _journal.Audit((seq, tick, utc) => new PersistWriteFailed(seq, tick, utc, v.RmsId, f.What, false, f.Error, "同步补写"));
            await TryPersistSyncAsync(v, async () => {
                await _io.SaveProgressAsync(v, sync: true).ConfigureAwait(false);
                await _io.SaveExtraCellsAsync(v, sync: true).ConfigureAwait(false);
            }, "异步写补写").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// yzc: 段许可更新 记录 / 清除挂起（唯一写 HoldBlocker 的地方）。b = null 表示清除；
    /// yzc: 记挂起时同时退出待重评估（两套记账互斥）；阻塞位置与阻塞车不变时保留起始拍，挂起超时据此计算。
    /// </summary>
    public void SetHold(VehicleRuntime v, PermitBlocker? b) {
        if (b == null) { v.HoldBlocker = null; return; }
        ClearPendingReeval(v);
        if (v.HoldBlocker == null || v.HoldBlocker.Step != b.Step || v.HoldBlocker.BlockedByRmsId != b.BlockedByRmsId)
            v.HoldSinceTick = _ticks.Now;
        v.HoldBlocker = b;
    }

    /// <summary>
    /// yzc: 段许可更新 进待重评估（§8.9 开发规格 3.6）：清挂起（没有"谁挡我"，不能进等待图、不能设挂起计时），置标记；
    /// yzc: 已在清单里时保留进入时刻（超时从第一次进入算），只更新细分原因。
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

    /// <summary>yzc: 段许可更新 出待重评估：签发成功 / 路线结束 / 取消 / 离线 / 故障 / 维护 / 新路线下发时调用</summary>
    public static void ClearPendingReeval(VehicleRuntime v) { v.PendingReeval = false; v.PendingCause = DeferCause.None; }
}
