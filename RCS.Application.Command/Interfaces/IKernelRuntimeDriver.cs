using System.Threading.Tasks;

namespace Kean.Application.Command.Interfaces
{
    /// <summary>
    /// 内核后台运行驱动器（应用层单例契约）：
    /// 隔离 Presentation.Rest 后台服务对 Domain.Kernel.KernelHost / KernelOptions 的直接耦合。
    /// </summary>
    public interface IKernelRuntimeDriver
    {
        /// <summary>配置是否启用内核（Mode != Off）</summary>
        bool IsEnabled { get; }

        /// <summary>当前会话是否已挂载</summary>
        bool IsRunning { get; }

        /// <summary>定时拍周期（毫秒）</summary>
        int TickMs { get; }

        /// <summary>执行器 / 业务桥接周期（毫秒）</summary>
        int BridgeTickMs { get; }

        /// <summary>启动失败重试间隔（秒，0 表示不重试）</summary>
        int StartRetrySec { get; }

        /// <summary>推进一拍内核定时循环（未挂载时为空操作）</summary>
        Task PumpAsync();

        /// <summary>推进一拍派车执行器（未挂载或非 Active 时为空操作）；派车计算在后台进行，不在本拍等待</summary>
        Task PumpExecutorAsync();

        /// <summary>推进一拍业务桥接：入池、取放货、确认（未挂载或非 Active 时为空操作）</summary>
        Task PumpBridgeAsync();
    }
}
