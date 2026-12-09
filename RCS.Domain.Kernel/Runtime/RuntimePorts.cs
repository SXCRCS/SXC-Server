// shk：迁自 kernel-demo Scheduling.Contracts/Ports.cs（第 53-58、71-80 行）（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

// yzc: 时钟注入（方案 §7.1，T1）：内核只通过它取时间，仿真 / 回放可替换
// shk：生产宿主应注入单调时钟（Kean.Domain.Kernel.Runtime.MonotonicClock）：拍号由 UtcNow 换算，NTP 回拨会让拍号倒退、窗口与超时全部错乱【迁移方案§5-C-10】
public interface IClock {
    DateTime UtcNow { get; }
}

/// <summary>
/// shk：载货可通行性扩展点（宿主 → 规划器）：按车的载货状态判断某格能否进入（旧系统规则：载货时有货货位 / 预留空货位变墙，
/// shk：字典"载货 / 空载不能通行"等，见迁移方案 §4.1）。宿主从库存快照（WCS_CELL）实现。
/// shk：阶段 0 只冻结接口；规划器接入属缺口 G-1，由线 A 后续落地。实现必须是纯读（线程池并行规划会同时调用）【迁移方案§4.1 / §7.1-G-1】
/// </summary>
public interface IPassabilityProvider {
    /// <summary>shk：layer 层 cellIdx 格对 load 载货状态的车是否可进入；buildId 为地图版本，库存快照不属于该版本时应返回保守结果（不可进入）</summary>
    bool CanEnter(long buildId, int layer, int cellIdx, LoadState load);
}

