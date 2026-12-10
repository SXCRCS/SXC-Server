using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/VehicleStateRules.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

using static Kean.Domain.Kernel.Enums.VehicleLife;
using static Kean.Domain.Kernel.Enums.VehicleStateCause;

/// <summary>
/// yzc: 【章节8.3-Shk-车辆状态机】E-10 R9：车辆状态机的**纯规则**（无状态、不依赖 SiteRuntime，可单测、可整体移植到主程序）：
/// yzc: ① §8.3.2 生命周期迁移总表；② §8.3.1 对外状态投影；③ §8.11 重建判定（状态写组自身不一致时怎么判）；④ §8.13 离线超时判定。
/// yzc: 运行时（SiteRuntime.VehicleState.cs）只做"调规则 + 统一副作用"，规则本身只在这里改
/// </summary>
public static class VehicleStateRules {

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】§8.3.2 迁移总表：(来源, 目标) → 允许的原因。不在表内 = 实现缺陷（拒绝 + 严重告警 + 审计，见附录 A #40）</summary>
    private static readonly Dictionary<(VehicleLife From, VehicleLife To), VehicleStateCause[]> LegalEdges = new() {
        [(Locating, Locating)]       = new[] { ManualRegister },
        [(Locating, Schedulable)]    = new[] { SelfConsistent },
        [(Locating, Fault)]          = new[] { DeviceFault, StopStepOutOfRange },
        [(Locating, Maintenance)]    = new[] { PositionInconsistent, ManualEnterMaintenance, OfflineTimeout },   // yzc: E-10 R3：离线超时转维护
        [(Schedulable, Locating)]    = new[] { WentOffline, ManualRegister },
        [(Schedulable, Fault)]       = new[] { Stalled, OutOfRange, StopStepOutOfRange, ClosingTimeout, DeviceFault, FinishTimeout },   // yzc: 【章节9.4-Shk-死锁与活性】FinishTimeout
        [(Schedulable, Maintenance)] = new[] { PositionInconsistent, ManualEnterMaintenance },
        [(Fault, Locating)]          = new[] { ManualExit, ManualRegister },
        [(Fault, Fault)]             = new[] { DeviceFault, StopStepOutOfRange },
        [(Fault, Maintenance)]       = new[] { ManualEnterMaintenance },
        [(Maintenance, Locating)]    = new[] { ManualExit, ManualRegister },
        [(Maintenance, Maintenance)] = new[] { ManualEnterMaintenance },
    };

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】迁移总表查询（迁移入口与验收共用）</summary>
    public static bool IsLegal(VehicleLife from, VehicleLife to, VehicleStateCause cause) =>
        LegalEdges.TryGetValue((from, to), out var causes) && Array.IndexOf(causes, cause) >= 0;

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】§8.3.1 对外状态投影（VehicleRuntime.State 与落库写组共用这一条规则）</summary>
    public static VehicleState Project(VehicleLife life, bool online, bool hasRoute) => life switch {
        Locating => online ? VehicleState.Locating : VehicleState.Offline,
        Schedulable => hasRoute ? VehicleState.Working : VehicleState.Idle,
        Fault => VehicleState.Fault,
        _ => VehicleState.Maintenance,
    };

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】人工处置态（故障 / 维护）：只有人工能让它离开</summary>
    public static bool IsManualHold(VehicleLife life) => life is Fault or Maintenance;

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】E-10 R7：重建判定结果。Life = 重建后的生命周期；KeepCause / SinceUtc / Detail = 人工处置态原样还原的原因、进入时刻、说明
    /// yzc: （非人工态为 null：按"重启重建"初始化）；OfflineSinceUtc = 库里写组为不在线时的离线起点（离线超时跨重启连续）；Issues = 写组自身不一致的说明（每条发 Critical 告警）
    /// </summary>
    public sealed record RebuildDecision(VehicleLife Life, VehicleStateCause? KeepCause, DateTime? SinceUtc, string? Detail,
                                         DateTime? OfflineSinceUtc, IReadOnlyList<string> Issues);

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】E-10 R7 §8.11 ②：按状态写组决定重建后的生命周期。宁可多等人工，不能洗白：
    /// yzc: ① 无写组（旧数据）→ 按对外状态兜底（故障 / 维护保持，其余定位中）；
    /// yzc: ② 写组的生命周期与对外投影只要有一个是人工处置态 → 按人工态（两者都是人工态但不同 → 以生命周期为准），并报不一致；
    /// yzc: ③ 都不是人工态 → 定位中（空闲 / 作业中由路线派生，不从库里还原）；写组违反不变量（可调度却不在线）只报不一致；
    /// yzc: ④ 进入时刻 / 离线起点在未来（时钟回拨）→ 钳到当前时刻并报不一致
    /// </summary>
    public static RebuildDecision Rebuild(VehicleStateRecord? rec, VehicleState fallbackState, DateTime nowUtc) {
        if (rec == null) {
            var fb = fallbackState switch { VehicleState.Fault => Fault, VehicleState.Maintenance => Maintenance, _ => Locating };
            return new RebuildDecision(fb, null, null, null, null, Array.Empty<string>());
        }
        var issues = new List<string>();
        bool byLife = IsManualHold(rec.Life);
        var stateLife = rec.State switch { VehicleState.Fault => Fault, VehicleState.Maintenance => Maintenance, _ => (VehicleLife?)null };
        VehicleLife life;
        if (byLife) {
            life = rec.Life;
            if (stateLife != rec.Life)
                issues.Add($"状态写组的生命周期 {rec.Life} 与对外状态 {rec.State} 不一致，按生命周期 {rec.Life} 重建");
        } else if (stateLife is VehicleLife sl) {
            life = sl;
            issues.Add($"状态写组的生命周期 {rec.Life} 与对外状态 {rec.State} 不一致，按人工处置态 {sl} 重建（不洗白）");
        } else {
            life = Locating;
            if (rec.Life == Schedulable && !rec.Online)
                issues.Add("状态写组为“可调度且不在线”，违反不变量“不在线 ⇒ 非可调度”，按定位中重建");
        }
        var since = rec.SinceUtc;
        if (since > nowUtc) { issues.Add($"状态写组的进入时刻 {since:O} 晚于当前 {nowUtc:O}（时钟回拨？），钳到当前"); since = nowUtc; }
        DateTime? offline = null;
        if (!rec.Online) {
            var o = rec.OnlineSinceUtc ?? rec.SinceUtc;
            if (o > nowUtc) { issues.Add($"状态写组的离线起点 {o:O} 晚于当前，钳到当前"); o = nowUtc; }
            offline = o;
        }
        bool keep = IsManualHold(life);
        // yzc: 生命周期取自对外状态（②后半）时，写组里的原因是另一维的，不可信：按"重启重建"记原因，进入时刻仍保留（时长不清零）
        return new RebuildDecision(life, keep && byLife ? rec.Cause : null, keep ? since : null, keep ? rec.Reason : null, offline, issues);
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】E-10 R3 §8.13：离线超时判定——定位中且不在线、超过阈值（拍）；阈值 ≤ 0 = 关闭。故障 / 维护车本来就等人工，不计</summary>
    public static bool OfflineTimedOut(VehicleLife life, bool online, DateTime onlineSinceUtc, DateTime nowUtc, int thresholdTicks, double tickMs) =>
        thresholdTicks > 0 && life == Locating && !online && (nowUtc - onlineSinceUtc).TotalMilliseconds >= thresholdTicks * tickMs;
}
