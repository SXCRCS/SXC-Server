using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：时钟注入契约（方案 §7.1，T1）；废弃的 IPassabilityProvider（已由 GoodsState 替代）已移除
namespace Kean.Domain.Kernel.Runtime;

// yzc: 时钟注入（方案 §7.1，T1）：内核只通过它取时间，仿真 / 回放可替换
// shk：生产宿主应注入单调时钟（Kean.Domain.Kernel.Runtime.MonotonicClock）：拍号由 UtcNow 换算，NTP 回拨会让拍号倒退、窗口与超时全部错乱【迁移方案§5-C-10】
public interface IClock {
    DateTime UtcNow { get; }
}
