using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Kean.Domain.Kernel.Legacy;
namespace Kean.Domain.Kernel
{
    /// <summary>
    /// 内核实例持有者（单例）
    /// shk：内核 SiteRuntime 需要地图（线 C）、存储（线 B）、设备端口（线 D）都就绪后才能构造，所以不直接注册进容器，
    /// shk：而由 StartKernel 命令组装成 KernelSession 后挂到这里；命令处理器、应用服务、旧作业门控经它取当前会话。未挂载 = 内核未启动【迁移方案§2.3.3】
    /// shk：E-1 改为按会话挂载：一次启动的内核、网关、链路、执行器作为整体挂上 / 卸下，避免只换了内核、网关还连着旧实例【迁移方案§2.3.12 E-1】
    /// </summary>
    public sealed class KernelHost
    {
        private readonly object _sync = new();
        private KernelSession? _session;

        /// <summary>
        /// shk：启停闸：StartKernel（组装 + 取写权 + 挂载）与 StopKernel（卸载 + 回收）都先取它、串行执行。作用逻辑：组装里会取写权（库里令牌加一），
        /// shk：并发启动若都去取，后取的一方会把先挂载那一方的令牌顶掉、让它被围栏拒写；停止与启动交错也可能卸下刚组装一半的会话【TCP车辆链路补齐方案 T7】
        /// </summary>
        public SemaphoreSlim LifecycleGate { get; } = new(1, 1);

        /// <summary>shk：当前会话（未启动为 null）</summary>
        public KernelSession? Session { get { lock (_sync) return _session; } }

        /// <summary>当前内核实例（未启动为 null）</summary>
        public ISiteRuntime? Runtime => Session?.Runtime;

        /// <summary>当前派车执行器（未启动或 E-3 前为 null）</summary>
        public DispatchCoordinator? Coordinator => Session?.Coordinator;

        /// <summary>当前运行模式（未启动为 Off）</summary>
        public KernelMode Mode => Session?.Mode ?? KernelMode.Off;

        /// <summary>内核是否以 Active 挂载（旧作业门控、人工入口转调统一按此判断）</summary>
        public bool IsActive => Mode == KernelMode.Active;

        /// <summary>
        /// shk：挂载会话；已有会话时拒绝（返回 false），作用逻辑：同一进程同一时刻只允许一个内核写者，重启必须先 Detach 并回收旧会话【迁移方案§2.3.12 E-1】
        /// </summary>
        public bool Attach(KernelSession session)
        {
            lock (_sync)
            {
                if (_session != null) return false;
                _session = session;
                return true;
            }
        }

        /// <summary>
        /// 卸载内核实例
        /// shk：返回被卸下的会话，由调用方 DisposeAsync；之后 Runtime 为 null，命令处理器按"内核未启动"拒绝
        /// </summary>
        public KernelSession? Detach()
        {
            lock (_sync)
            {
                var old = _session;
                _session = null;
                return old;
            }
        }
    }
}
