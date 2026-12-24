namespace Kean.Domain.Kernel.Runtime;

// 时钟注入：内核只通过它取时间，仿真 / 回放可替换
// 生产宿主应注入单调时钟（Kean.Domain.Kernel.Runtime.MonotonicClock）：拍号由 UtcNow 换算，NTP 回拨会让拍号倒退、窗口与超时全部错乱
public interface IClock {
    DateTime UtcNow { get; }
}
