using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Position.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节6.3-Shk-位置事件】位置事件处理（方案 v0.7E §6.3，E-3 重构，E-9 第二轮）：过滤 → 定位 → 处置 三段。
// yzc: 过滤只看事件本身与排序基准（与车辆状态无关）：F0 契约规范化 → F1 统一排序 → F2 未确认 → F3 已结束路线；
// yzc: 定位是纯函数（只读车辆记录 + 一个布尔量"已证明更新"，返回 原地 / 推进 / 迟到 / 窗外）；处置按（车辆状态 × 定位结果）查表。
// yzc: E-9：新旧只有一个口径（排序基准，PositionOrdering），原"有序号在 F1 判、只有设备时间在 L2/L4 判"两套口径合一；
// yzc: 基准随位置组落库；非常规结果写结构化审计 PositionEventHandled；另含 §6.3.5 已完成步校验。

/// <summary>yzc: 【章节6.3-Shk-位置事件】§6.3.3 定位结果</summary>
internal enum LocateKind {
    InPlace,   // yzc: 原地：格 ∈ 原地集 A*（锚点格；无活跃路线时并上车尾格）
    Advance,   // yzc: 推进：格在待走区 W 中第一次出现（段 = 残余 / 当前路线，步 = s）
    Stale,     // yzc: 迟到：只在已走区 H，或歧义（H ∩ W）且不能证明更新
    Outside,   // yzc: 窗外：以上都不是（作业中 = 越界；空闲 / 定位中 = 不自洽）
}

internal readonly record struct LocateResult(LocateKind Kind, bool OnResidual = false, int Step = -1, string Why = "");

/// <summary>yzc: 【章节6.3-Shk-位置事件】处置的结果：不处理 / 只算"已看到" / 状态或占用已变（重评估）</summary>
internal enum ApplyOutcome { Ignored, Seen, Changed }

/// <summary>
/// yzc: 【章节6.3-Shk-位置事件】E-9 一条位置事件的处理上下文（过滤段产出，定位 / 处置 / 审计共用）：
/// yzc: Key = 规范化后的排序键；BasisBefore = 处理前的排序基准；ProvenNewer = F1 已证明它比该车见过的所有事件都新
/// </summary>
internal readonly record struct PositionInput(VehiclePositionEvent E, PositionOrderKey Key, PositionOrderKey BasisBefore,
                                              bool ProvenNewer, VehicleState StateBefore, int ConfirmedBefore);

public sealed partial class SiteRuntime {

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】§6.3.2 过滤
    // =====================================================================

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】排序基准的生命周期（落库随位置组，见 BuildProgressRecord；shk：线 B 起随整行快照 BuildSnapshot【迁移方案§2.3.8】）
    // =====================================================================

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】§6.3.3 定位
    // =====================================================================

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】§6.3.4 处置
    // =====================================================================

    // =====================================================================
    // yzc: 【章节6.3-Shk-位置事件】§6.3.5 已完成步（任务进度上的 CompletedStep）
    // =====================================================================

}
