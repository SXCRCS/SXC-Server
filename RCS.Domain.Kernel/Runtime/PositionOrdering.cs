using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/PositionOrdering.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节6.3-Shk-位置事件】E-9 排序（纯函数，无状态）：位置事件"新旧"只有这一个口径。
// yzc: ① 规范化（§6.3.2 F0）：只采信车型声明过的排序字段；缺了声明的主维度 = 适配层违约；
// yzc: ② 比较（F1）：事件排序键 vs 该车排序基准 → 更新 / 更旧 / 不能判定；
// yzc: ③ 推进：通过 F1 的事件（含未确认事件、任何车辆状态）把基准推到它。
// yzc: 主维度 = 序号（会话内单调，跨会话按会话号字典序）；车型不声明序号时 = 设备时间。主维度判不出（兼容口径清零后 / 旧数据）时退回设备时间。
// yzc: 移植时原样搬走：不依赖 SiteRuntime，单测可直接覆盖。

/// <summary>yzc: 【章节6.3-Shk-位置事件】F1 比较结论</summary>
internal enum OrderVerdict {
    Newer,     // yzc: 已证明更新：定位段的歧义（L2）按推进、倒退上报（L3，#34）可判越界
    Older,     // yzc: 已证明不更新（≤ 基准）：F1 丢弃
    Unknown,   // yzc: 判不出（基准为空等）：照常定位，但歧义按迟到
}

/// <summary>yzc: 【章节6.3-Shk-位置事件】F0 规范化结果：Key 只含声明过的字段；Violation 非空 = 违约原因（丢弃）</summary>
internal readonly record struct NormalizedOrder(PositionOrderKey Key, string? Violation);

/// <summary>yzc: 【章节6.3-Shk-位置事件】F1 比较结果：TimeContradicts = 序号证明更新、同会话下设备时间却早于基准（违约，只记审计）</summary>
internal readonly record struct OrderComparison(OrderVerdict Verdict, bool TimeContradicts);

internal static class PositionOrdering {

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】注册校验（§5.3 / §6.3.1）：可排序（序号或设备时间至少其一）；声明会话号必须同时声明序号。
    /// yzc: 返回 null = 合格，否则为拒绝原因
    /// </summary>
    public static string? ValidateCapability(PositionReportingCapability cap) {
        if (!cap.HasMonotonicSequence && !cap.HasDeviceTime) return "位置上报既无序号也无设备时间，不满足 §6.3.1 可排序义务";
        if (cap.HasSeqEpoch && !cap.HasMonotonicSequence) return "声明了序号会话号却没有声明序号，§6.3.1 会话号只对序号有意义";
        return null;
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】F0 规范化：未声明的字段一律忽略（不信任）；声明了的主维度缺失 = 违约。
    /// yzc: 辅维度（同时声明序号与设备时间时的设备时间）缺失不算违约，只是少一项交叉校验
    /// </summary>
    public static NormalizedOrder Normalize(VehiclePositionEvent e, PositionReportingCapability cap) {
        long? seq = cap.HasMonotonicSequence ? e.Seq : null;
        int? epoch = cap.HasMonotonicSequence && cap.HasSeqEpoch ? e.SeqEpoch : null;
        DateTime? t = cap.HasDeviceTime ? e.DeviceUtc : null;
        string? violation =
            cap.HasMonotonicSequence && e.Seq == null ? "车型声明了序号，事件缺序号"
          : cap.HasMonotonicSequence && cap.HasSeqEpoch && e.SeqEpoch == null ? "车型声明了序号会话号，事件缺会话号"
          : !cap.HasMonotonicSequence && e.DeviceUtc == null ? "车型只声明了设备时间，事件缺设备时间"
          : null;
        return new NormalizedOrder(new PositionOrderKey(epoch, seq, t), violation);
    }

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】F1 比较：主维度序号（会话号不同按会话号定新旧）；序号判不出时退回设备时间；都判不出 = Unknown。
    /// yzc: 相等一律算"不更新"（重复事件）
    /// </summary>
    public static OrderComparison Compare(PositionOrderKey key, PositionOrderKey basis) {
        if (key.Seq is long s && basis.Seq is long bs) {
            int ke = key.Epoch ?? 0, be = basis.Epoch ?? 0;
            bool newer = ke != be ? ke > be : s > bs;
            bool contradicts = newer && ke == be && key.DeviceUtc is DateTime t && basis.DeviceUtc is DateTime bt && t < bt;
            return new OrderComparison(newer ? OrderVerdict.Newer : OrderVerdict.Older, contradicts);
        }
        if (key.DeviceUtc is DateTime t2 && basis.DeviceUtc is DateTime bt2)
            return new OrderComparison(t2 > bt2 ? OrderVerdict.Newer : OrderVerdict.Older, false);
        return new OrderComparison(OrderVerdict.Unknown, false);
    }

    /// <summary>yzc: 【章节6.3-Shk-位置事件】推进基准：序号维取事件的（连同会话号），设备时间取大（单调）</summary>
    public static PositionOrderKey Advance(PositionOrderKey basis, PositionOrderKey key) => new(
        key.Seq != null ? key.Epoch : basis.Epoch,
        key.Seq ?? basis.Seq,
        key.DeviceUtc is DateTime t && (basis.DeviceUtc is not DateTime bt || t > bt) ? t : basis.DeviceUtc);

    /// <summary>
    /// yzc: 【章节6.3-Shk-位置事件】兼容口径（车型未声明会话号）上线：只清序号维（设备重启后序号归零不被永久丢弃），设备时间维保留——
    /// yzc: 清零后主维度判不出时退回设备时间，失联期间积压的旧事件仍能被证明更旧（原实现整个清零，旧事件全部"已证明更新"）
    /// </summary>
    public static PositionOrderKey ClearSequence(PositionOrderKey basis) => basis with { Epoch = null, Seq = null };
}
