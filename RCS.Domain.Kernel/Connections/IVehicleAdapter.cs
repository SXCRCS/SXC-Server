using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
// shk：迁自 kernel-demo Scheduling.Contracts/IVehicleAdapter.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Connections，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Connections;

/// <summary>
/// 车型语义接口：Kernel 调用它来展开邻居、查耗时、判断通行约束。
/// 这里声明的都是"车型行为差异"，不含任何通信协议内容。
/// yzc: v0.7（方案 §5.1，修复方案 T11）：
/// yzc: ① 按车型（ModelId）注册、无状态——单车的轴、载货、倍率都通过 MotionContext 传入；
/// yzc: ② 删除 CurrentAxis / LoadedHeightState 两个单车运行时属性；
/// yzc: ③ GetDuration 是唯一耗时来源，起步加速、停车减速也由它计入，内核规划器不再自己加；
/// yzc: ④ Expand 不含 Wait（Wait 由内核统一生成，固定推进 1 拍）；
/// yzc: ⑤ 删除 MaxLagCells / ReportPeriodMs 等散装属性，改为能力位记录。
/// </summary>
// yzc: 避让候选是"车型语义"（方案 §5.1、§11.1），所以适配器同时就是候选生成器：契约 IEvasionCandidateGenerator 在契约包，实现在适配层
public interface IVehicleAdapter : IEvasionCandidateGenerator {
    // === 车型与能力位 ===
    string ModelId { get; }
    VehicleKind Kind { get; }
    RoutingMode Routing { get; }
    DeviceCapabilities Devices { get; }
    PositionReportingCapability PositionReporting { get; }
    HeightProfile HeightProfile { get; }
    /// <summary>shk：车型安全几何解释版本（v0.4 vehicle_runtime.model_version / route.model_version）：Footprint、可入性等几何规则变化时加一；默认 1【迁移方案§2.3.8】</summary>
    long ModelVersion => 1;

    // === 动作展开与耗时 ===

    /// <summary>yzc: 返回所有合法的移动邻居（不含 Wait）；不判断占用，占用由内核 PathPlanner 统一判（方案 §5.1）</summary>
    IEnumerable<MoveOption> Expand(SiteMap map, Pose pose, MotionContext ctx);

    /// <summary>yzc: 动作耗时，已乘 ctx.TimingMultiplier，含起步加速（ctx.FromStandstill）与停车减速（action.StopAtEnd）；不取整，取整到拍由内核做</summary>
    TimeSpan GetDuration(MoveAction action, MotionContext ctx);

    /// <summary>静态可入性（不看其他车）：货位方向、载货能否进入等</summary>
    bool CanEnterPose(SiteMap map, Pose pose, TravelAxis enterAxis, LoadState load);

    /// <summary>yzc: 运动中的占格（方案 §5.4）：四向车直行 {当前, 下一格}，原地动作只占当前格；内核据此生成时间窗口径</summary>
    IReadOnlyList<int> Footprint(Pose from, Pose to, MoveAction action);

    // yzc: 避让候选 GenerateEvasionCandidates(SiteMap, EvasionRequest) 继承自 IEvasionCandidateGenerator（方案 §11.1），
    // yzc: 替换原占位签名 GenerateEvasionCandidates(SiteMap, Pose)——原签名拿不到他车占用与降级级别，无法生成合法候选
}
