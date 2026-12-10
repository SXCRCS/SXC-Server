using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/RouteStateRules.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

using static Kean.Domain.Kernel.Enums.RouteStatus;
using static Kean.Domain.Kernel.Enums.RouteStateCause;

/// <summary>
/// yzc: 【章节10-Shk-指令与任务状态机】E-11 路线状态机的**纯规则**（无状态、不依赖 SiteRuntime，可单测、可整体移植到主程序；与 VehicleStateRules 同构）：
/// yzc: ① §10.2 合法边表：(来源, 目标) → 允许的原因；② 终态 / 活跃 / 可签发 / 可重发判定；③ 停稳证据 → 终态映射（收尾意图、取消属性优先）；
/// yzc: ④ 待发命令状态边表（避让规格 §16.5，已接受是吸收态）；⑤ §10.5 重建判定（含"结束写组崩在两步之间"）。
/// yzc: 运行时（SiteRuntime.RouteState.cs）只做"调规则 + 统一副作用"，规则本身只在这里改
/// </summary>
public static class RouteStateRules {

    // yzc: 【章节10-Shk-指令与任务状态机】停稳证据类原因：适配层结束类进度带有效停稳步时，终态按 TerminalOnStop 决定（失败 / 拒绝 / 已取消三者之一）
    private static readonly RouteStateCause[] StopCauses = { DeviceFailed, DeviceRejected, DeviceCancelled };
    // yzc: 【章节10-Shk-指令与任务状态机】进收尾中的原因（无有效停稳证据 / 越界 / 停稳步越界 / 下发结果未知超时）
    private static readonly RouteStateCause[] ClosingCauses = { DeviceFailed, DeviceRejected, DeviceCancelled, OutOfRange, StopStepOutOfRange, DispatchTimeout };

    private static readonly RouteStatus[] Active = { Planned, Dispatched, Executing };
    private static readonly RouteStatus[] NonTerminal = { Planned, Dispatched, Executing, Closing };

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】§10.2 合法边表。不在表内 = 实现缺陷（拒绝 + 严重告警 + 审计，附录 A #40 可切回抛异常）</summary>
    private static readonly Dictionary<(RouteStatus From, RouteStatus To), RouteStateCause[]> LegalEdges = Build();

    private static Dictionary<(RouteStatus, RouteStatus), RouteStateCause[]> Build() {
        var d = new Dictionary<(RouteStatus, RouteStatus), RouteStateCause[]> {
            [(Planned, Dispatched)] = new[] { DispatchReturned },
            [(Planned, Executing)] = new[] { ExecutionEvidence },
            [(Dispatched, Executing)] = new[] { ExecutionEvidence },
            [(Closing, Closing)] = ClosingCauses,   // yzc: 自环：收尾中再收到不可采信的结束类进度 / 越界 / 停稳步越界——只审计，意图与计时不变
        };
        foreach (var f in Active) d[(f, Closing)] = ClosingCauses;
        foreach (var f in NonTerminal) {
            d[(f, Completed)] = new[] { DeviceCompleted };
            // yzc: 失败：带停稳步的失败类进度、采信残余 / 已替换旧路线的停稳步；被覆盖（只发生在活跃路线上，见下）
            d[(f, Failed)] = StopCauses.Append(SupersededStop).ToArray();
            d[(f, Rejected)] = StopCauses;
            // yzc: 已取消：带停稳步的结束类进度（取消中 / 收尾意图为已取消）、采信旧路线停稳步时处于取消中、人工登记位置
            d[(f, Cancelled)] = StopCauses.Append(SupersededStop).Append(ManualRegister).ToArray();
        }
        foreach (var f in Active) d[(f, Failed)] = d[(f, Failed)].Append(Superseded).ToArray();
        return d;
    }

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】合法边查询（迁移入口与验收共用）</summary>
    public static bool IsLegal(RouteStatus from, RouteStatus to, RouteStateCause cause) =>
        LegalEdges.TryGetValue((from, to), out var causes) && Array.IndexOf(causes, cause) >= 0;

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】终态：完成 / 失败 / 已取消 / 拒绝，不再迁移</summary>
    public static bool IsTerminal(RouteStatus s) => s is Completed or Failed or Cancelled or Rejected;

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】活跃（还在正常执行）：已规划 / 已下发 / 执行中</summary>
    public static bool IsActive(RouteStatus s) => s is Planned or Dispatched or Executing;

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】可签发新增许可：活跃且未请求取消（收尾中 / 取消中只等停稳证据）</summary>
    public static bool AcceptsGrants(RouteStatus s, CancelMode? cancel) => IsActive(s) && cancel == null;

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】下发结果未知时可同号重发：活跃且未请求取消（收尾中 / 取消中的路线重发 = 把已作废的命令再发给设备）</summary>
    public static bool ShouldResend(RouteStatus s, CancelMode? cancel) => IsActive(s) && cancel == null;

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】结束类进度 → 迁移原因</summary>
    public static RouteStateCause CauseOf(KernelTaskStatus s) => s switch {
        KernelTaskStatus.Rejected => DeviceRejected,
        KernelTaskStatus.Cancelled => DeviceCancelled,
        _ => DeviceFailed,
    };

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】§10.3 停稳证据 / 收尾的终态（也是进收尾中时记下的收尾意图）：
    /// yzc: ① 已请求取消 → 已取消（作业已被取消，设备报失败 / 拒绝也按取消收口，原因字段保留设备原话）；
    /// yzc: ② 已在收尾中 → 沿用收尾意图（如下发超时收尾后，内核为要证据发的取消回来 → 仍是失败，不是业务取消）；
    /// yzc: ③ 否则按设备原话：失败 / 拒绝 / 已取消
    /// </summary>
    public static RouteStatus TerminalOnStop(RouteStatus? intent, CancelMode? cancel, KernelTaskStatus evt) =>
        cancel != null ? Cancelled
        : intent is RouteStatus i ? i
        : evt switch { KernelTaskStatus.Rejected => Rejected, KernelTaskStatus.Cancelled => Cancelled, _ => Failed };

    /// <summary>yzc: 【章节10-Shk-指令与任务状态机】采信残余 / 已替换旧路线的停稳步时当前路线的终态：取消中 → 已取消，否则失败</summary>
    public static RouteStatus TerminalOnSupersededStop(CancelMode? cancel) => cancel != null ? Cancelled : Failed;

    // ==================== 待发命令状态（避让规格 §16.5）====================

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11 待发命令状态边表：已准备 → 已发送 / 结果未知 / 已接受；已发送 → 已接受 / 结果未知；
    /// yzc: 结果未知 → 已发送（同号重发返回）/ 已接受；**已接受是吸收态**（有了接收证据，任何"发送返回 / 抛异常"都不能把它降级）
    /// </summary>
    public static bool CommandCanAdvance(DispatchStatus from, DispatchStatus to) => (from, to) switch {
        (DispatchStatus.Prepared, DispatchStatus.Sent or DispatchStatus.Unknown or DispatchStatus.Accepted) => true,
        (DispatchStatus.Sent, DispatchStatus.Accepted or DispatchStatus.Unknown) => true,
        (DispatchStatus.Unknown, DispatchStatus.Sent or DispatchStatus.Accepted) => true,
        _ => false,
    };

    // ==================== 重建判定（§10.5 / §8.11）====================

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】重建判定结果：State = 重建后当前路线的状态记录（无路线时 = 最近一条终态记录，可为 null）；
    /// yzc: EndedButRouteKept = 位置组已记本路线终态、库里路线记录却还在（结束写组崩在"写位置组"与"删路线"之间）→ 补完删除，路线不复活；
    /// yzc: Issues = 不一致说明（每条发告警）
    /// </summary>
    public sealed record RebuildDecision(RouteStateRecord? State, bool EndedButRouteKept, IReadOnlyList<string> Issues);

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】§10.5 重建判定（纯函数）：
    /// yzc: ① 库里没有当前路线：保留终态记录作"最近一条路线结果"（重报终态去重、快照），非终态记录无主 → 丢弃并报不一致；
    /// yzc: ② 记录与当前路线号匹配：终态 → EndedButRouteKept；非终态 → 原样还原（含收尾意图、取消属性）；
    /// yzc: ③ 不匹配 / 无记录（旧数据）：收尾中标记（E-7 ClosingRouteId）匹配 → 收尾中（意图 = 失败）；否则 → 已下发（保守：可能已在执行，按已下发对账）；
    /// yzc:    ClosingRouteId 是冗余字段，与记录冲突时取更保守的一方（任一说收尾中即收尾中）
    /// </summary>
    public static RebuildDecision Rebuild(RouteStateRecord? rec, string? closingRouteId, string? routeId, DateTime nowUtc) {
        var issues = new List<string>();
        if (routeId == null) {
            if (rec != null && !IsTerminal(rec.Status))
                issues.Add($"位置组记录路线 {rec.RouteId} 为 {rec.Status}，但库里没有这条路线，按无路线重建");
            return new RebuildDecision(rec != null && IsTerminal(rec.Status) ? rec : null, false, issues);
        }
        bool closingMark = closingRouteId == routeId;
        if (rec != null && rec.RouteId == routeId) {
            if (IsTerminal(rec.Status))
                return new RebuildDecision(rec, true, issues);
            if (closingMark && rec.Status != Closing) {
                issues.Add($"路线 {routeId} 的状态记录为 {rec.Status}，收尾中标记却指向它，按收尾中重建（更保守）");
                return new RebuildDecision(rec with { Status = Closing, Intent = rec.Intent ?? Failed, Cause = DeviceFailed }, false, issues);
            }
            if (rec.SinceUtc > nowUtc) { issues.Add($"路线 {routeId} 状态记录的进入时刻晚于当前（时钟回拨？），钳到当前"); rec = rec with { SinceUtc = nowUtc }; }
            return new RebuildDecision(rec, false, issues);
        }
        if (rec != null && !IsTerminal(rec.Status))
            issues.Add($"位置组的路线状态记录属于 {rec.RouteId}，与当前路线 {routeId} 不符，按兜底规则重建");
        var fb = closingMark
            ? new RouteStateRecord(routeId, Closing, DeviceFailed, Failed, null, nowUtc, "重启兜底：收尾中标记")
            : new RouteStateRecord(routeId, Dispatched, DispatchReturned, null, null, nowUtc, "重启兜底：无路线状态记录，按已下发");
        return new RebuildDecision(fb, false, issues);
    }
}
