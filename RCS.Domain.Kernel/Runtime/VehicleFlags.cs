using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 车辆冻结与等待标记（只在循环线程上调用）：
/// ① 下发结果未知冻结（EnterDispatchUnknown / ClearDispatchUnknown）；写库没写成的冻结在 StoreQueue；
/// ② 段许可等待记账：挂起 SetHold、待重评估 EnterPendingReeval / ClearPendingReeval（两套记账互斥）。
/// 只依赖日志、拍号与共享场地状态，不回调任何上层领域服务。
/// </summary>
internal sealed class VehicleFlags(RuntimeContext ctx)
{
    private readonly KernelConfig _cfg = ctx.Cfg;
    private readonly SiteState _state = ctx.State;
    private readonly SiteTicks _ticks = ctx.Ticks;
    private readonly KernelJournal _journal = ctx.Journal;

    /// <summary>进入"下发结果未知"冻结：新增许可冻结（已获许可不撤销），从下一个重发周期起按同一路线号重发</summary>
    public void EnterDispatchUnknown(VehicleRuntime v, Exception ex) {
        int now = _ticks.Now;
        v.FreezeDispatch(now, now + _cfg.DispatchRetryIntervalTicks);
        ClearPendingReeval(v);
        _journal.Raise(AlarmLevel.Critical, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 路线 {v.Route!.RouteId} 下发抛异常、结果未知：{ex.Message}。不回滚，保留新路线与已获许可，冻结新增许可，按同一路线号重发");
    }

    /// <summary>
    /// 解除"下发结果未知"冻结（同号重发义务随之解除），场地变化版本号加一，让排队的请求与待重评估的许可重新判。
    /// msg 为空不告警（路线结束时静默清）
    /// </summary>
    public void ClearDispatchUnknown(VehicleRuntime v, string? msg) {
        if (!v.DispatchUnknown) return;
        v.UnfreezeDispatch();
        _state.ChangeVersion++;
        if (msg != null) _journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {msg}");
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
