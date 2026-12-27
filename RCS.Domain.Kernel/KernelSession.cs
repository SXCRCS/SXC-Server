using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Vehicles;

namespace Kean.Domain.Kernel
{
    /// <summary>
    /// 一次内核运行会话：由 StartKernel 组装（地图 → 存储 → 链路 → 网关 → 内核 → 恢复），挂到 KernelHost；StopKernel 按"先停发、再断链路、最后停内核"的顺序回收。
    /// 作用逻辑：把一次启动建出来的全部长生命周期对象收在一处，宿主只管 Pump 与关停，人工命令 / 投影经 KernelHost.Session 取用
    /// </summary>
    public sealed class KernelSession : IAsyncDisposable
    {
        private readonly Action<string>? _log;
        private readonly IDisposable _storeScope;
        private int _disposed;
        private readonly SemaphoreSlim _executorPump = new(1, 1);   // 执行器拍在途标志；关停时取走不还，等在途的一拍做完、之后不再进
        private readonly SemaphoreSlim _bridgePump = new(1, 1);     // 桥接拍在途标志，同上

        /// <summary>由 StartKernelCommandHandler 构造；调用方负责在构造后再打开链路</summary>
        internal KernelSession(KernelMode mode, SitePublication publication, SiteRuntime runtime, TcpVehicleGateway gateway,
                               VehicleLinkSession link, IClock clock, IDisposable storeScope, Action<string>? log)
        {
            _storeScope = storeScope;
            Mode = mode;
            Publication = publication;
            Runtime = runtime;
            Gateway = gateway;
            Link = link;
            Clock = clock;
            _log = log;
        }

        /// <summary>Active 时挂上派车执行器、作业库、移动网关（Shadow 不挂）</summary>
        internal void AttachDispatch(DispatchCoordinator coordinator, IJobStore jobs, IMoveGateway moves, Kean.Domain.Kernel.Legacy.BusinessBridge? bridge = null,
                                     StrategyConfig? strategy = null, IReadOnlyList<ChargerConfig>? chargers = null)
        {
            Coordinator = coordinator;
            Jobs = jobs;
            Moves = moves;
            Bridge = bridge;
            Strategy = strategy;
            Chargers = chargers ?? Array.Empty<ChargerConfig>();
        }

        /// <summary>Active 生效的策略配置（含按 Kernel:Charging / 旧字典绑定的充电参数）；Shadow 为 null。状态查询 / 验收用</summary>
        public StrategyConfig? Strategy { get; private set; }

        /// <summary>Active 的充电位（地图充电格，桩名 = 格码）；Shadow 为空</summary>
        public IReadOnlyList<ChargerConfig> Chargers { get; private set; } = Array.Empty<ChargerConfig>();

        /// <summary>业务桥接（Active；Shadow 为 null）；由宿主的桥接循环按 Kernel:Bridge:TickMs 调 TickAsync</summary>
        public Kean.Domain.Kernel.Legacy.BusinessBridge? Bridge { get; private set; }

        /// <summary>桥接一拍（会话已关停或非 Active 直接返回）；异常在桥接内部只告警；独立循环，不等派车轮</summary>
        public async Task PumpBridgeAsync()
        {
            if (Bridge is null || !await _bridgePump.WaitAsync(0).ConfigureAwait(false)) return;
            try { if (Volatile.Read(ref _disposed) == 0) await Bridge.TickAsync().ConfigureAwait(false); }
            finally { _bridgePump.Release(); }
        }

        /// <summary>投影写入器（Off 不建；Kernel:Projection:Enabled = false 时为 null）</summary>
        public Kean.Domain.Kernel.Legacy.ProjectionWriter? Projection { get; private set; }

        /// <summary>挂上投影写入器（组装时调用，会话关停时先于内核停止）</summary>
        internal void AttachProjection(Kean.Domain.Kernel.Legacy.ProjectionWriter projection) => Projection = projection;

        /// <summary>内核时钟（单调）</summary>
        public IClock Clock { get; }

        /// <summary>作业库（Active；Shadow 为 null）</summary>
        public IJobStore? Jobs { get; private set; }

        /// <summary>派车执行器的移动网关（查询请求状态用；Active；Shadow 为 null）</summary>
        public IMoveGateway? Moves { get; private set; }

        /// <summary>当前内核拍号（与派车执行器同源）</summary>
        public int NowTick => Runtime.TickOfUtc(Clock.UtcNow);

        /// <summary>运行模式（Shadow = 只观察不下发；Active = 接管调度）</summary>
        public KernelMode Mode { get; }

        /// <summary>本次使用的地图发布（build_id、格码对照）</summary>
        public SitePublication Publication { get; }

        /// <summary>内核实例</summary>
        public SiteRuntime Runtime { get; }

        /// <summary>TCP 车辆网关（下发端口 + 上报端口）</summary>
        public TcpVehicleGateway Gateway { get; }

        /// <summary>车辆链路会话</summary>
        public VehicleLinkSession Link { get; }

        /// <summary>派车执行器（Active；Shadow 为 null）</summary>
        public DispatchCoordinator? Coordinator { get; private set; }

        /// <summary>已自动登记的车数（诊断用）</summary>
        public int AutoRegistered => Volatile.Read(ref _autoRegistered);
        private bool _waitRegistration;
        public void WaitForRegistration() => _waitRegistration = true;
        public bool ShutdownSucceeded { get; private set; } = true;
        internal int _autoRegistered;

        /// <summary>
        /// 定时拍：内核 Pump（晚点顺延、停滞检测、活性、恢复结束判定等）；作用逻辑：由 KernelBackground 的 PeriodicTimer 按 Kernel:TickMs 调用，
        /// 只做内核自己的拍（派车执行器不在这里，见 PumpExecutorAsync）；单拍异常只记日志不中断定时（下一拍照常）
        /// </summary>
        public async Task PumpAsync()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try { await Runtime.PumpAsync().ConfigureAwait(false); }
            catch (Exception ex) { _log?.Invoke($"内核定时拍异常：{ex.Message}"); }
        }

        /// <summary>
        /// 执行器拍（Active；由宿主的执行器循环按 Kernel:Bridge:TickMs 调用）：重启对账 → 常规对账 → 放回堵死的单 → 按节拍开派车轮（后台算，不在本拍等）。
        /// 业务桥接走自己的循环（PumpBridgeAsync）；两边改执行器状态都经执行器锁，写作业库都经作业库自己的写锁，每次写库各用各的数据库作用域
        /// </summary>
        public async Task PumpExecutorAsync()
        {
            if (_waitRegistration && AutoRegistered < Link.DeviceNos.Count) return;
            if (Coordinator is not { } c || !await _executorPump.WaitAsync(0).ConfigureAwait(false)) return;
            try { if (Volatile.Read(ref _disposed) == 0) await c.TickAsync(NowTick).ConfigureAwait(false); }
            catch (Exception ex) { _log?.Invoke($"派车执行器定时拍异常：{ex.Message}"); }
            finally { _executorPump.Release(); }
        }

        /// <summary>派车侧停下：中断在算的派车轮，等在途的执行器拍、桥接拍、提交做完；返回后不再有计算、认领或写作业库</summary>
        private async Task StopDispatchAsync()
        {
            Coordinator?.RequestStop();
            await _executorPump.WaitAsync().ConfigureAwait(false);
            await _bridgePump.WaitAsync().ConfigureAwait(false);
            if (Coordinator is { } c) await c.StopAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// 关停：先停派车与桥接（它们不拿着锁等库，很快就停），再：
        /// ① 先封链路下行口（Galaxis 只封本会话发送口、不关共享 TCP：网关排空期间即使有残留重发 / 急停 / 自恢复也发不出去）
        /// ② 网关停（关停屏障、定时器停、邮箱排空、补写落库失败状态、未完成等待失败收尾）③ 内核停（单写者线程退出）④ 等业务单、作业、避让统计在写的都有结果，不另设时限（SQL 有自己的限时），没写成的记日志。
        /// 每步单独容错，前一步失败不影响后一步，保证端口与线程都能回收；可重复调用
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // 先停投影循环（之后不再写旧表）
            if (Projection is { } pj) { try { await pj.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { ShutdownSucceeded = false; _log?.Invoke($"停止投影失败：{ex.Message}"); } }
            try { await StopDispatchAsync().ConfigureAwait(false); } catch (Exception ex) { ShutdownSucceeded = false; _log?.Invoke($"停止派车失败：{ex.Message}"); }
            try { await Link.CloseAsync().ConfigureAwait(false); } catch (Exception ex) { ShutdownSucceeded = false; _log?.Invoke($"关闭车辆链路失败：{ex.Message}"); }
            try { await Gateway.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { ShutdownSucceeded = false; _log?.Invoke($"关闭车辆网关失败：{ex.Message}"); }
            try { await Runtime.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { ShutdownSucceeded = false; _log?.Invoke($"停止内核失败：{ex.Message}"); }
            if (Runtime.UnsavedAtStop is { Count: > 0 } left) _log?.Invoke($"停机时 {string.Join("、", left)} 还有内容没写进库，库里是旧的（占用只多不少），重启后按库里的恢复");
            if (Bridge is { } bridge && await bridge.DrainAsync().ConfigureAwait(false) is { Count: > 0 } rows) _log?.Invoke($"停机时 {string.Join("、", rows)} 没写进库，重启后按库里的接着做");   // 业务桥接写完还可能写作业，所以排在作业前面
            if (Jobs is IPersistentJobStore jobs && await jobs.DrainAsync().ConfigureAwait(false) is { Count: > 0 } orders) _log?.Invoke($"停机时 {string.Join("、", orders)} 没写进库，重启后按库里的接着做");
            if (Coordinator is { } co) await co.StatsWritten.ConfigureAwait(false);
            try { _storeScope.Dispose(); } catch (Exception ex) { ShutdownSucceeded = false; _log?.Invoke($"释放存储作用域失败：{ex.Message}"); }
        }
    }
}
