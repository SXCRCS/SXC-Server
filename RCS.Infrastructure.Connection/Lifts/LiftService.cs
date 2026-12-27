using Kean.Domain;
using Kean.Domain.Device;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Lifts;
using Kean.Domain.Device.Protocols;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection.Lifts
{
    /// <summary>
    /// shk：提升机换层服务：唯一写提升机 DB1 的地方。每个方法做完一步就返回，不记换层进度（重启后从哪一步接着做由车辆执行器判断），只记最近下发、应答过的任务号；
    /// shk：只保留同一台提升机的写串行化（每台一把锁，只在写的那一下持有，等待期间不持有，所以等待中也能人工复位 / 重发）。
    /// shk：提升机按设备号（T_DEVICE_MAIN.DEVICE_ID）找：设备参数 server / writeTag / readTag 建 S7 通道，conveyor{层} 为各层层间线设备号。
    /// shk：设备第一次用到时从 T_DEVICE_MAIN 加载；找不到的设备 10 秒内不重复查库。设计见 docs/提升机换层重构设计.md 第三、五、七节。
    /// </summary>
    public sealed class LiftService : ILiftOperator
    {
        /// <summary>shk：轮询间隔（毫秒）</summary>
        public const int PollIntervalMs = 200;
        /// <summary>shk：同一条完成状态重复应答的最小间隔（毫秒）：PLC 还没扫到头 2 时再写一次</summary>
        private const int ReAckIntervalMs = 1000;
        /// <summary>shk：连续读失败多少次按故障返回（不是提升机故障码，Fault = 0）</summary>
        private const int MaxReadFailures = 10;
        /// <summary>shk：复位头字节写 0 之后隔多久再写 4（毫秒，同旧复位：让 PLC 先扫到 0）</summary>
        public const int ResetGapMs = 1000;
        /// <summary>取车前等提升机收走上一次的 6，最多等多久（毫秒）；到时还在就由这边清掉</summary>
        private const int ExitDoneWaitMs = 3000;
        /// <summary>等进车、等出车满 1 分钟写一条日志说明卡在哪个条件，之后每 10 分钟一条</summary>
        private static readonly TimeSpan WaitLogAfter = TimeSpan.FromMinutes(1), WaitLogEvery = TimeSpan.FromMinutes(10);

        /// <summary>shk：一台提升机：通道 + 各层层间线设备号 + 写锁</summary>
        public sealed class Unit(string deviceId, ILiftChannel channel, IReadOnlyDictionary<int, uint> targets)
        {
            public string DeviceId { get; } = deviceId;
            public ILiftChannel Channel { get; } = channel;
            /// <summary>shk：层号 → 层间线设备号（conveyor{层}）</summary>
            public IReadOnlyDictionary<int, uint> Targets { get; } = targets;
            public SemaphoreSlim WriteGate { get; } = new(1, 1);
            /// <summary>最近一次下发、最近一次应答的任务号</summary>
            internal volatile int Sent, Acked;
        }

        private readonly ILogger _logger;
        private readonly Func<CancellationToken, Task<IReadOnlyDictionary<string, Unit>>> _load;
        private readonly SemaphoreSlim _loadGate = new(1, 1);
        private readonly int _pollMs;
        private readonly int _resetGapMs;
        private IReadOnlyDictionary<string, Unit> _units;
        private DateTime _loadedAt = DateTime.MinValue;

        /// <summary>shk：容器构造：从 T_DEVICE_MAIN 加载提升机，连接按设备参数 connection 从容器取（SiemensPlcConnection 单例，实现 IOpcTagIo）</summary>
        public LiftService(IServiceProvider services, IScopeFactory<IDeviceRepository> devices, ILogger<LiftService> logger)
            : this(logger, ct => LoadAsync(services, devices, logger, ct), PollIntervalMs, ResetGapMs)
        {
        }

        /// <summary>shk：测试构造：直接给提升机清单</summary>
        public LiftService(ILogger logger, IReadOnlyDictionary<string, Unit> units, int pollMs = PollIntervalMs, int resetGapMs = ResetGapMs)
            : this(logger, _ => Task.FromResult(units), pollMs, resetGapMs)
        {
        }

        private LiftService(ILogger logger, Func<CancellationToken, Task<IReadOnlyDictionary<string, Unit>>> load, int pollMs, int resetGapMs)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _load = load;
            _pollMs = pollMs;
            _resetGapMs = resetGapMs;
        }

        // =====================================================================
        // shk：单步操作
        // =====================================================================

        public Task<LiftResult> SendPickupAsync(string lift, int layer, int taskNo, CancellationToken ct = default) =>
            RunAsync(lift, "取车", ct, async unit =>
            {
                if (!unit.Targets.TryGetValue(layer, out var target))
                {
                    return LiftResult.Fail($"提升机 {lift} 没配 conveyor{layer}，不能到 {layer} 层");
                }
                var s = await LeaveLastAsync(unit, taskNo, true, ct).ConfigureAwait(false);
                if (s.HasTaken(taskNo))
                {
                    return LiftResult.Success;   // 自动重试时提升机其实已经收下：不再写
                }
                if (s.Faulted)
                {
                    return LiftResult.Fail($"提升机 {lift} 故障，故障码 {s.State}", s.State);
                }
                if (s.CabinOccupied)
                {
                    return LiftResult.Fail($"提升机 {lift} 轿厢里还有车或托盘，等它空了再叫");   // 人删了换层记录、车其实还在里面时，不能把提升机叫走
                }
                await SettleDoneAsync(unit, ct).ConfigureAwait(false);
                var r = await CommandAsync(unit, ElevatorCommand.Pickup, taskNo, target, false, ct).ConfigureAwait(false);
                if (r.Ok) _logger.LogInformation(DomainParameter.LogEventId, "提升机 {Lift}：下发取车，任务号 {TaskNo}，{Layer} 层，目标设备 {Target}。", lift, taskNo, layer, target);
                return r;
            });

        public Task<LiftResult> WaitEntryReadyAsync(string lift, int layer, int taskNo, CancellationToken ct = default) =>
            RunAsync(lift, "等进车", ct, unit => WaitAsync(unit, taskNo, s => s.EntryReady(layer), ct));

        public Task<LiftResult> EntryDoneAndSendAsync(string lift, int toLayer, int taskNo, CancellationToken ct = default) =>
            RunAsync(lift, "进车完成并送车", ct, async unit =>
            {
                if (!unit.Targets.TryGetValue(toLayer, out var target))
                {
                    return LiftResult.Fail($"提升机 {lift} 没配 conveyor{toLayer}，不能送到 {toLayer} 层");
                }
                // shk：确认 .0 轿厢有物（车已在轿厢）再写 5
                bool taken = false;
                var occupied = await WaitAsync(unit, 0, s => (taken = s.HasTaken(taskNo)) || s.CabinOccupied, ct).ConfigureAwait(false);
                if (!occupied.Ok || taken)
                {
                    return occupied;   // 提升机已经收下这次送车（人工重发过）：不再写
                }
                var r = await CommandAsync(unit, ElevatorCommand.Send, taskNo, target, true, ct).ConfigureAwait(false);
                if (r.Ok) _logger.LogInformation(DomainParameter.LogEventId, "提升机 {Lift}：已写入车完成 5，下发送车，任务号 {TaskNo}，{Layer} 层，目标设备 {Target}。", lift, taskNo, toLayer, target);
                return r;
            });

        public Task<LiftResult> WaitExitReadyAsync(string lift, int toLayer, int taskNo, CancellationToken ct = default) =>
            RunAsync(lift, "等出车", ct, unit => WaitAsync(unit, taskNo, s => s.ExitReady(toLayer), ct));

        public Task<LiftResult> ExitDoneAsync(string lift, CancellationToken ct = default) =>
            RunAsync(lift, "出车完成", ct, async unit =>
            {
                await WriteAsync(unit, c => c.WriteExitDoneAsync(ct), ct).ConfigureAwait(false);
                _logger.LogInformation(DomainParameter.LogEventId, "提升机 {Lift}：已写出车完成 6，提升机解锁。", lift);
                return LiftResult.Success;
            });

        public async Task<(LiftResult Result, ElevatorStatus Status)> ReadStatusAsync(string lift, CancellationToken ct = default)
        {
            ElevatorStatus status = null;
            var r = await RunAsync(lift, "读状态", ct, async unit =>
            {
                status = await unit.Channel.ReadStatusAsync(ct).ConfigureAwait(false);
                return status == null ? LiftResult.Fail($"提升机 {lift} 状态读不出来") : LiftResult.Success;
            }).ConfigureAwait(false);
            return (r, r.Ok ? status : null);
        }

        public Task<LiftResult> ResetAsync(string lift, CancellationToken ct = default) =>
            RunAsync(lift, "复位", ct, async unit =>
            {
                await WriteAsync(unit, async c =>
                {
                    await c.WriteHeadAsync(ElevatorProtocol.HeadClear, ct).ConfigureAwait(false);
                    if (_resetGapMs > 0) await Task.Delay(_resetGapMs, ct).ConfigureAwait(false);
                    await c.WriteHeadAsync(ElevatorProtocol.HeadReset, ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                _logger.LogInformation(DomainParameter.LogEventId, "提升机 {Lift}：复位（头字节先 0 后 4）。", lift);
                return LiftResult.Success;
            });

        public Task<LiftResult> ResendAsync(string lift, ElevatorCommand command, int taskNo, uint target, CancellationToken ct = default) =>
            RunAsync(lift, "重发", ct, async unit =>
            {
                await LeaveLastAsync(unit, taskNo, false, ct).ConfigureAwait(false);
                var r = await CommandAsync(unit, command, taskNo, target, false, ct).ConfigureAwait(false);
                if (r.Ok) _logger.LogInformation(DomainParameter.LogEventId, "提升机 {Lift}：人工重发 {Command}，任务号 {TaskNo}，目标设备 {Target}。", lift, command, taskNo, target);
                return r;
            });

        public async Task<(bool Found, uint Target)> GetTargetAsync(string lift, int layer, CancellationToken ct = default)
        {
            var unit = await FindAsync(lift, ct).ConfigureAwait(false);
            return unit != null && unit.Targets.TryGetValue(layer, out var target) ? (true, target) : (false, 0u);
        }

        // =====================================================================
        // shk：内部
        // =====================================================================

        /// <summary>shk：找提升机、执行一步；没配 / 取消 / 异常都转成失败结果（不抛）</summary>
        private async Task<LiftResult> RunAsync(string lift, string action, CancellationToken ct, Func<Unit, Task<LiftResult>> step)
        {
            try
            {
                var unit = await FindAsync(lift, ct).ConfigureAwait(false);
                if (unit == null)
                {
                    return LiftResult.Fail($"提升机 {lift} 不存在或通道建不起来（检查 T_DEVICE_MAIN 的驱动、connection、server、writeTag、readTag）");
                }
                return await step(unit).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return LiftResult.Fail($"提升机 {lift} {action}被取消");
            }
            catch (Exception ex)
            {
                _logger.LogError(DomainParameter.LogEventId, ex, "提升机 {Lift}：{Action}出错。", lift, action);
                return LiftResult.Fail($"提升机 {lift} {action}出错：{ex.Message}");
            }
        }

        /// <summary>
        /// 等提升机从上一单里出来，返回这时的状态。停在别的任务号的"完成"（上一单在应答前被取消，只写过 6）时不收新命令：先头写 2 应答，没应答上每秒再写一次；
        /// waitRunning：上一单取车被取消、提升机还在路上的，也等它做完，不然新命令会被它丢掉。提升机在做自己的托盘不用等，它会排队。没有超时，只随 ct 取消。
        /// </summary>
        private async Task<ElevatorStatus> LeaveLastAsync(Unit unit, int taskNo, bool waitRunning, CancellationToken ct)
        {
            var lastAck = DateTime.MinValue;
            var logAt = DateTime.UtcNow + WaitLogAfter;
            while (true)
            {
                var s = await unit.Channel.ReadStatusAsync(ct).ConfigureAwait(false);
                bool last = s.TaskNo != taskNo && (s.Completed || waitRunning && s.Running && s.TaskNo == unit.Sent && s.TaskNo != unit.Acked);
                if (!last)
                {
                    return s;
                }
                if (s.Completed && DateTime.UtcNow - lastAck >= TimeSpan.FromMilliseconds(ReAckIntervalMs))
                {
                    await AckAsync(unit, s.TaskNo, ct).ConfigureAwait(false);
                    lastAck = DateTime.UtcNow;
                    _logger.LogInformation(DomainParameter.LogEventId, "提升机 {Lift}：上一单任务号 {TaskNo} 的完成没应答过，先应答（头写 2）再下发。", unit.DeviceId, s.TaskNo);
                }
                if (DateTime.UtcNow >= logAt)
                {
                    logAt = DateTime.UtcNow + WaitLogEvery;
                    _logger.LogWarning(DomainParameter.LogEventId, "提升机 {Lift}：上一单任务号 {TaskNo} 一直没做完（状态 {State}），新的取车 {Next} 还不能下发。", unit.DeviceId, s.TaskNo, s.State, taskNo);
                }
                await Task.Delay(_pollMs, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// 取车前确认上一次的 6 提升机已经收走（收到后它自己清掉 5、6）：6 和新取车挤在它的同一个扫描周期里，可能刚锁上又被 6 解开。
        /// 等 3 秒还在，或只剩 5，就由这边清掉（协议：下发取车时上位机也清 5、6）。读不出来就不管，照常下发
        /// </summary>
        private async Task SettleDoneAsync(Unit unit, CancellationToken ct)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ExitDoneWaitMs);
            try
            {
                var (entry, exit) = await unit.Channel.ReadDoneAsync(ct).ConfigureAwait(false);
                while (exit && DateTime.UtcNow < until)
                {
                    await Task.Delay(_pollMs, ct).ConfigureAwait(false);
                    (entry, exit) = await unit.Channel.ReadDoneAsync(ct).ConfigureAwait(false);
                }
                if (!entry && !exit)
                {
                    return;
                }
                await WriteAsync(unit, c => c.ClearDoneAsync(ct), ct).ConfigureAwait(false);
                _logger.LogWarning(DomainParameter.LogEventId, "提升机 {Lift}：上一次的{What}提升机没有清掉，取车前由调度清掉。", unit.DeviceId, exit ? "出车完成 6" : "入车完成 5");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(DomainParameter.LogEventId, ex, "提升机 {Lift}：取车前核对 5、6 出错，照常下发。", unit.DeviceId);
            }
        }

        /// <summary>写命令：（入车完成 5、）字节 1~7，最后头写 1。头写 1 之前出错 = 肯定没下发；头写 1 出错 = 说不清</summary>
        private async Task<LiftResult> CommandAsync(Unit unit, ElevatorCommand command, int taskNo, uint target, bool entryDone, CancellationToken ct)
        {
            bool head = false;
            try
            {
                await WriteAsync(unit, async c =>
                {
                    if (entryDone) await c.WriteEntryDoneAsync(ct).ConfigureAwait(false);
                    await c.WriteCommandBodyAsync(command, taskNo, target, ct).ConfigureAwait(false);
                    head = true;
                    unit.Sent = taskNo;
                    await c.WriteHeadAsync(ElevatorProtocol.HeadCommand, ct).ConfigureAwait(false);
                }, ct).ConfigureAwait(false);
                return LiftResult.Success;
            }
            catch (Exception ex) when (head)
            {
                _logger.LogError(DomainParameter.LogEventId, ex, "提升机 {Lift}：任务号 {TaskNo} 头写 1 出错，提升机收到没有说不清。", unit.DeviceId, taskNo);
                return new LiftResult(false, $"提升机 {unit.DeviceId} 头字节写 1 出错，收到没有说不清：{ex.Message}", MaybeSent: true);
            }
        }

        /// <summary>应答完成：头写 2</summary>
        private static async Task AckAsync(Unit unit, int taskNo, CancellationToken ct)
        {
            await WriteAsync(unit, c => c.WriteHeadAsync(ElevatorProtocol.HeadAck, ct), ct).ConfigureAwait(false);
            unit.Acked = taskNo;
        }

        /// <summary>shk：同一台提升机的写入串行</summary>        /// <summary>shk：同一台提升机的写入串行</summary>
        private static async Task WriteAsync(Unit unit, Func<ILiftChannel, Task> write, CancellationToken ct)
        {
            await unit.WriteGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await write(unit.Channel).ConfigureAwait(false);
            }
            finally
            {
                unit.WriteGate.Release();
            }
        }

        /// <summary>
        /// shk：轮询 DB2 直到 ready 满足。看到本任务号（taskNo &gt; 0）"完成"就头写 2 应答（PLC 没扫到时每秒再写一次）；
        /// 应答过、或提升机空闲而任务号还是本任务号，才说明这条命令做完了；之前读到的门控是上一单留下的，不算（taskNo = 0 不管任务号）。
        /// shk：提升机报故障立即返回故障；连续读失败 MaxReadFailures 次返回失败。没有超时，只随 ct 取消。
        /// </summary>
        private async Task<LiftResult> WaitAsync(Unit unit, int taskNo, Func<ElevatorStatus, bool> ready, CancellationToken ct)
        {
            var failures = 0;
            var lastAck = DateTime.MinValue;
            DateTime begin = DateTime.UtcNow, logAt = begin + WaitLogAfter;
            while (true)
            {
                ElevatorStatus s;
                try
                {
                    s = await unit.Channel.ReadStatusAsync(ct).ConfigureAwait(false);
                    failures = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (++failures >= MaxReadFailures)
                    {
                        return LiftResult.Fail($"提升机 {unit.DeviceId} 连续 {failures} 次读状态失败：{ex.Message}");
                    }
                    await Task.Delay(_pollMs, ct).ConfigureAwait(false);
                    continue;
                }
                if (s.Faulted)
                {
                    return LiftResult.Fail($"提升机 {unit.DeviceId} 故障，故障码 {s.State}", s.State);
                }
                if (taskNo > 0 && s.IsCompleted(taskNo) && DateTime.UtcNow - lastAck >= TimeSpan.FromMilliseconds(ReAckIntervalMs))
                {
                    await AckAsync(unit, taskNo, ct).ConfigureAwait(false);
                    lastAck = DateTime.UtcNow;
                    _logger.LogInformation(DomainParameter.LogEventId, "提升机 {Lift}：任务号 {TaskNo} 完成，已应答（头写 2）。", unit.DeviceId, taskNo);
                }
                else if ((taskNo == 0 || unit.Acked == taskNo || s.Idle && s.TaskNo == taskNo) && ready(s))
                {
                    return LiftResult.Success;
                }
                if (DateTime.UtcNow >= logAt)
                {
                    logAt = DateTime.UtcNow + WaitLogEvery;
                    _logger.LogWarning(DomainParameter.LogEventId, "提升机 {Lift}：任务号 {TaskNo} 已等 {Seconds:0} 秒，提升机现在状态 {State}、任务号 {Now}、层号 {Layer}，有物 {Occupied}、到位 {AtFloor}、允许进 {Enter}、允许出 {Exit}。",
                        unit.DeviceId, taskNo, (DateTime.UtcNow - begin).TotalSeconds, s.State, s.TaskNo, s.Layer, s.CabinOccupied, s.AtFloor, s.AllowEnter, s.AllowExit);
                }
                await Task.Delay(_pollMs, ct).ConfigureAwait(false);
            }
        }

        private async Task<Unit> FindAsync(string lift, CancellationToken ct)
        {
            if (_units != null && _units.TryGetValue(lift ?? "", out var unit))
            {
                return unit;
            }
            await _loadGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_units == null || (!_units.ContainsKey(lift ?? "") && DateTime.UtcNow - _loadedAt > TimeSpan.FromSeconds(10)))
                {
                    _units = await _load(ct).ConfigureAwait(false);
                    _loadedAt = DateTime.UtcNow;
                }
                return _units.TryGetValue(lift ?? "", out unit) ? unit : null;
            }
            finally
            {
                _loadGate.Release();
            }
        }

        /// <summary>shk：从 T_DEVICE_MAIN 加载全部提升机（DeviceType.Elevator）；单台建不起来只告警跳过</summary>
        private static async Task<IReadOnlyDictionary<string, Unit>> LoadAsync(IServiceProvider services, IScopeFactory<IDeviceRepository> devices, ILogger logger, CancellationToken ct)
        {
            var units = new Dictionary<string, Unit>();
            IEnumerable<Domain.Device.Models.Device> list;
            using (var scope = devices.Create())
            {
                list = (await scope.Service.GetDevices().ConfigureAwait(false)).Where(d => d.Type == DeviceType.Elevator).ToList();
            }
            foreach (var device in list)
            {
                ct.ThrowIfCancellationRequested();
                if (units.ContainsKey(device.Id))
                {
                    continue;
                }
                try
                {
                    var p = device.Parameter;
                    var connectionName = p?.Value<string>("connection");
                    var connectionType = string.IsNullOrEmpty(connectionName) ? null
                        : typeof(IDeviceConnection).Assembly.GetType($"{typeof(IDeviceConnection).Namespace}.{connectionName}");
                    if (connectionType == null || services.GetService(connectionType) is not IOpcTagIo io)
                    {
                        logger.LogWarning(DomainParameter.LogEventId, "提升机 {Device}：连接 {Connection} 取不到或不支持按字节地址写，不能换层。", device.Id, connectionName);
                        continue;
                    }
                    var channel = new S7LiftChannel(io, p.Value<string>("server"), p.Value<string>("writeTag"), p.Value<string>("readTag"));
                    var targets = new Dictionary<int, uint>();
                    foreach (var prop in p.Properties())
                    {
                        if (prop.Name.StartsWith("conveyor", StringComparison.Ordinal)
                            && int.TryParse(prop.Name.AsSpan("conveyor".Length), out var layer)
                            && uint.TryParse(prop.Value.ToString(), out var target))
                        {
                            targets[layer] = target;
                        }
                    }
                    units.Add(device.Id, new Unit(device.Id, channel, targets));
                }
                catch (Exception ex)
                {
                    logger.LogWarning(DomainParameter.LogEventId, ex, "提升机 {Device}：建通道出错，不能换层。", device.Id);
                }
            }
            logger.LogInformation(DomainParameter.LogEventId, "提升机服务已加载 {Count} 台提升机（{Ids}）。", units.Count, string.Join(',', units.Keys));
            return units;
        }
    }
}
