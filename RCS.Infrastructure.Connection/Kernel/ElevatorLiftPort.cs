using Kean.Domain.Device;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DeviceInstruction = Kean.Domain.Device.Models.Instruction;
using ElevatorDevice = Kean.Domain.Device.Models.Device;

namespace Kean.Infrastructure.Connection.Kernel
{
    /// <summary>
    /// shk：提升机乘梯端口（实现内核的 ILiftPort，TCP车辆链路补齐方案 L3）：复用旧程序的提升机驱动（ElevatorStandardDriver）和连接（SiemensPlcConnection，OPC UA），
    /// shk：报文、时序、门控位与旧程序一致，不重写通讯；不往数据库建 rms_instructions / Instruction 行（旧 AutoSend 作业看不到，不会抢发），指令只在内存里构造用于驱动编码。
    /// shk：旧程序对应关系：
    /// shk：  进梯 RequestEntryAsync = 发 ElevatorPickup(1502)，目标设备 conveyor{层}，等"完成"并回 Ack，再等进车门控（AutoGenerateCommandHandler.cs:124-207、AutoSendCommandHandler.cs:160-191 / 445）；
    /// shk：  乘梯 RideAsync = 先写 Flag5 入车完成（AutoFinishRmsTaskCommandHandler.cs:376-383），再发 ElevatorSend(1503)，目标设备 conveyor{目标层}，等"完成"并回 Ack，再等出车门控；
    /// shk：  出梯完成 ExitDoneAsync = 写 Flag6（AutoReceiveFourCommandHandler.cs:859-863、AutoReceiveFourEventHandler_UpdateCellLocked.cs:161-164）。
    /// shk：作用逻辑：同一台提升机的操作用 SemaphoreSlim 串行化；ct 取消（超时由内核控制）→ 停止等待返回 false；异常记日志后返回 false；ExitDone 失败只记日志不抛。
    /// shk：层号 = 内核地图层号 = 旧程序 WCS_CELL.f_z（旧程序用它拼 coord{层} / conveyor{层}），不做偏移【TCP车辆链路补齐方案 L3】
    /// </summary>
    public sealed class ElevatorLiftPort : ILiftPort
    {
        /// <summary>shk：轮询间隔（毫秒）：等空闲 / 等完成 / 等门控都按这个间隔读一次提升机</summary>
        private const int PollIntervalMs = 200;

        /// <summary>shk：连续读提升机失败多少次就放弃本次操作（读 OPC 偶发失败容忍，持续失败不空等到超时）</summary>
        private const int MaxConsecutiveReadFailures = 10;

        /// <summary>shk：内存指令号范围：旧程序用 1001~30000，这里用 30001~32767 避免与旧指令撞号（旧接收处理器按指令号查库，查不到就忽略）；
        /// shk：上限 32767 是因为驱动按有符号 16 位解析回报的指令号</summary>
        private const int NumberMin = 30001;
        private const int NumberMax = 32767;

        // shk：提升机状态字节（读报文字节 8）的位定义，来源 RmsInstructionsScheduleCommandHandler.cs:4119-4269
        private const int BitLoaded = 1 << 0;       // bit0：梯内有货
        private const int BitLayerArrived = 1 << 1; // bit1：层到位
        private const int BitAllowEnter = 1 << 2;   // bit2：允许四向车进入
        private const int BitAllowExit = 1 << 3;    // bit3：允许四向车出轿厢

        private static int _number = NumberMin - 1;

        private readonly IReadOnlyDictionary<int, Unit> _units;
        private readonly ILogger<ElevatorLiftPort> _logger;

        /// <summary>shk：一台提升机：设备、驱动、连接和串行化信号量</summary>
        public sealed class Unit
        {
            public Unit(int liftId, ElevatorDevice device, IDriver driver, IDeviceConnection connection)
            {
                LiftId = liftId;
                Device = device;
                Driver = driver;
                Connection = connection;
            }

            /// <summary>shk：内核提升机编号（LiftOptions.Id）</summary>
            public int LiftId { get; }
            /// <summary>shk：提升机设备（Id 作连接的设备键，Parameter 取 conveyor{层}）</summary>
            public ElevatorDevice Device { get; }
            /// <summary>shk：原提升机驱动</summary>
            public IDriver Driver { get; }
            /// <summary>shk：原连接（SiemensPlcConnection）</summary>
            public IDeviceConnection Connection { get; }
            /// <summary>shk：同一台提升机的操作串行化</summary>
            public SemaphoreSlim Gate { get; } = new(1, 1);
        }

        /// <summary>shk：提升机一次读数：状态、指令号、开关位、故障码</summary>
        private readonly record struct Snapshot(DeviceState State, int Instruction, int Sensor, long Error);

        public ElevatorLiftPort(IReadOnlyDictionary<int, Unit> units, ILogger<ElevatorLiftPort> logger)
        {
            _units = units ?? throw new ArgumentNullException(nameof(units));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /*
         * 实现 Kean.Domain.Kernel.Vehicles.ILiftPort.RequestEntryAsync 方法
         */
        public async Task<bool> RequestEntryAsync(int rmsId, int liftId, int layer, CancellationToken ct = default)
        {
            if (!TryGetUnit(liftId, "进梯许可", out var unit))
            {
                return false;
            }
            if (!await EnterGateAsync(unit, "进梯许可", ct).ConfigureAwait(false))
            {
                return false;
            }
            try
            {
                var conveyor = ResolveConveyor(unit, layer);
                if (conveyor == null)
                {
                    return false;
                }
                // shk：1 叫梯到 layer：ElevatorPickup，目标设备 conveyor{layer}
                await RunInstructionAsync(unit, InstructionType.ElevatorPickup, conveyor, ct).ConfigureAwait(false);
                // shk：2 等进车门控：梯内无货 + 层到位 + 允许四向车进入（旧程序 bit0=0、bit1=1、bit2=1）
                await PollAsync(unit, s => (s.Sensor & BitLoaded) == 0 && (s.Sensor & BitLayerArrived) != 0 && (s.Sensor & BitAllowEnter) != 0, false, ct).ConfigureAwait(false);
                _logger.LogInformation(DomainParameter.LogEventId, "提升机 {LiftId}：车 {RmsId} 进梯许可通过，层 {Layer}。", liftId, rmsId, layer);
                return true;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}：车 {RmsId} 进梯许可等待被取消（超时），层 {Layer}。", liftId, rmsId, layer);
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogError(DomainParameter.LogEventId, ex, "提升机 {LiftId}：车 {RmsId} 进梯许可出错，层 {Layer}。", liftId, rmsId, layer);
                return false;
            }
            finally
            {
                unit.Gate.Release();
            }
        }

        /*
         * 实现 Kean.Domain.Kernel.Vehicles.ILiftPort.RideAsync 方法
         */
        public async Task<bool> RideAsync(int rmsId, int liftId, int fromLayer, int toLayer, CancellationToken ct = default)
        {
            if (!TryGetUnit(liftId, "乘梯", out var unit))
            {
                return false;
            }
            if (!await EnterGateAsync(unit, "乘梯", ct).ConfigureAwait(false))
            {
                return false;
            }
            try
            {
                var conveyor = ResolveConveyor(unit, toLayer);
                if (conveyor == null)
                {
                    return false;
                }
                // shk：1 车已在梯内：写 Flag5 入车完成（旧程序在换层的"取货"大任务完成时写；这里内核不经旧任务表，乘梯开始时写）
                await WriteAsync(unit, null, InstructionHeader.Flag5).ConfigureAwait(false);
                // shk：2 送到 toLayer：ElevatorSend，目标设备 conveyor{toLayer}（发送前要求设备空闲，RunInstructionAsync 里等）
                await RunInstructionAsync(unit, InstructionType.ElevatorSend, conveyor, ct).ConfigureAwait(false);
                // shk：3 等出车门控：层到位 + 允许四向车出轿厢（旧程序 bit1=1、bit3=1）
                await PollAsync(unit, s => (s.Sensor & BitLayerArrived) != 0 && (s.Sensor & BitAllowExit) != 0, false, ct).ConfigureAwait(false);
                _logger.LogInformation(DomainParameter.LogEventId, "提升机 {LiftId}：车 {RmsId} 乘梯到位，{From} 层 -> {To} 层，允许出梯。", liftId, rmsId, fromLayer, toLayer);
                return true;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}：车 {RmsId} 乘梯等待被取消（超时），{From} 层 -> {To} 层。", liftId, rmsId, fromLayer, toLayer);
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogError(DomainParameter.LogEventId, ex, "提升机 {LiftId}：车 {RmsId} 乘梯出错，{From} 层 -> {To} 层。", liftId, rmsId, fromLayer, toLayer);
                return false;
            }
            finally
            {
                unit.Gate.Release();
            }
        }

        /*
         * 实现 Kean.Domain.Kernel.Vehicles.ILiftPort.ExitDoneAsync 方法
         */
        public async Task ExitDoneAsync(int rmsId, int liftId, CancellationToken ct = default)
        {
            if (!TryGetUnit(liftId, "出梯完成", out var unit))
            {
                return;
            }
            if (!await EnterGateAsync(unit, "出梯完成", ct).ConfigureAwait(false))
            {
                return;
            }
            try
            {
                // shk：写 Flag6 出车完成（EncodeOutput(device, null, Flag6) = 头 6 + 9 个 0），照旧程序
                await WriteAsync(unit, null, InstructionHeader.Flag6).ConfigureAwait(false);
                _logger.LogInformation(DomainParameter.LogEventId, "提升机 {LiftId}：车 {RmsId} 出梯完成，已写出车完成。", liftId, rmsId);
            }
            catch (Exception ex)
            {
                // shk：失败只记日志不抛（与旧程序"出提升机解锁异常"一致）；提升机侧出车锁需现场人工复位
                _logger.LogError(DomainParameter.LogEventId, ex, "提升机 {LiftId}：车 {RmsId} 出梯完成写入失败，提升机出车锁可能未释放。", liftId, rmsId);
            }
            finally
            {
                unit.Gate.Release();
            }
        }

        /// <summary>shk：按内核提升机编号取提升机；没配的记日志返回 false</summary>
        private bool TryGetUnit(int liftId, string action, out Unit unit)
        {
            if (_units.TryGetValue(liftId, out unit))
            {
                return true;
            }
            _logger.LogWarning(DomainParameter.LogEventId, "{Action}：提升机 {LiftId} 没有建立端口（未配 DeviceId 或设备 / 驱动 / 连接建立失败）。", action, liftId);
            return false;
        }

        /// <summary>shk：进入该梯的串行区；ct 取消（拿不到）返回 false</summary>
        private async Task<bool> EnterGateAsync(Unit unit, string action, CancellationToken ct)
        {
            try
            {
                await unit.Gate.WaitAsync(ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}：{Action}排队等待被取消。", unit.LiftId, action);
                return false;
            }
        }

        /// <summary>shk：取设备参数 conveyor{层}（目标设备号，EncodeOutput 要求能解析成无符号整数）；取不到记日志返回 null</summary>
        private string ResolveConveyor(Unit unit, int layer)
        {
            var conveyor = unit.Device.Parameter?.Value<string>($"conveyor{layer}");
            if (!uint.TryParse(conveyor, out _))
            {
                _logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}（设备 {DeviceId}）：设备参数 conveyor{Layer} 缺失或不是数字（{Value}），无法到这一层。", unit.LiftId, unit.Device.Id, layer, conveyor);
                return null;
            }
            return conveyor;
        }

        /// <summary>
        /// shk：执行一条提升机指令：等设备空闲（旧 AutoSend 发送前要求 Idle）→ 写 Instruct → 等回报"完成"（状态 2 且指令号一致）→ 回 Ack。
        /// shk：旧程序里 Ack 由接收处理器（AutoReceiveCommandHandler，驱动 DecodeInput 附带 ack）在收到完成时自动写；这里也补写一次，防旧接收路径没认出内存指令而漏回，重复 Ack 无副作用。
        /// </summary>
        private async Task RunInstructionAsync(Unit unit, InstructionType type, string conveyor, CancellationToken ct)
        {
            await PollAsync(unit, s => s.State == DeviceState.Idle, true, ct).ConfigureAwait(false);

            var instruction = new DeviceInstruction
            {
                Type = type,
                Number = NextNumber(),
                OriginalDevice = unit.Device.Id,
                DestinationDevice = conveyor,
            };
            await WriteAsync(unit, instruction, InstructionHeader.Instruct).ConfigureAwait(false);
            _logger.LogInformation(DomainParameter.LogEventId, "提升机 {LiftId}：发送 {Type}，指令号 {Number}，目标设备 {Conveyor}。", unit.LiftId, type, instruction.Number, conveyor);

            await PollAsync(unit, s => s.State == DeviceState.Finished && s.Instruction == instruction.Number, false, ct).ConfigureAwait(false);
            try
            {
                await WriteAsync(unit, null, InstructionHeader.Acknowledge).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(DomainParameter.LogEventId, ex, "提升机 {LiftId}：指令号 {Number} 完成后写 Ack 失败（旧接收路径也会回 Ack，继续）。", unit.LiftId, instruction.Number);
            }
        }

        /// <summary>
        /// shk：轮询读提升机直到条件满足；ct 取消抛 OperationCanceledException；提升机报故障状态时只记一次告警继续等（现场复位后可恢复，超时由内核控制）。
        /// shk：ackStaleFinished = 等空闲时若看到上一条指令"完成"未被应答，补写一次 Ack 让它回到空闲。
        /// </summary>
        private async Task<Snapshot> PollAsync(Unit unit, Func<Snapshot, bool> done, bool ackStaleFinished, CancellationToken ct)
        {
            var acked = false;
            long warnedError = 0;
            while (true)
            {
                var snapshot = await ReadAsync(unit, ct).ConfigureAwait(false);
                if (done(snapshot))
                {
                    return snapshot;
                }
                if (ackStaleFinished && !acked && snapshot.State == DeviceState.Finished)
                {
                    acked = true;
                    await WriteAsync(unit, null, InstructionHeader.Acknowledge).ConfigureAwait(false);
                }
                if (snapshot.State == DeviceState.Error && snapshot.Error != warnedError)
                {
                    warnedError = snapshot.Error;
                    _logger.LogWarning(DomainParameter.LogEventId, "提升机 {LiftId}（设备 {DeviceId}）报故障状态，故障码 {Error}，继续等待恢复。", unit.LiftId, unit.Device.Id, snapshot.Error);
                }
                await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// shk：读一次提升机并用原驱动解码（与旧程序同一来源：connection.Read(设备号) → driver.DecodeInput，状态取 state、指令号取 instruction、开关位取 raw.sensor = 读报文字节 8）。
        /// shk：偶发读失败 / 报文无效重试，连续 MaxConsecutiveReadFailures 次才抛出。
        /// </summary>
        private async Task<Snapshot> ReadAsync(Unit unit, CancellationToken ct)
        {
            var failures = 0;
            while (true)
            {
                try
                {
                    var bytes = await unit.Connection.Read(unit.Device.Id).WaitAsync(ct).ConfigureAwait(false);
                    var data = bytes == null ? null : await unit.Driver.DecodeInput(unit.Device, bytes).ConfigureAwait(false);
                    if (data != null)
                    {
                        return new Snapshot(
                            data.State ?? DeviceState.Offline,
                            data.Instruction ?? 0,
                            data.Raw?.Value<int?>("sensor") ?? 0,
                            data.Error ?? 0);
                    }
                    throw new InvalidOperationException("提升机读到的报文为空或长度不足 10 字节。");
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (++failures >= MaxConsecutiveReadFailures)
                    {
                        _logger.LogError(DomainParameter.LogEventId, ex, "提升机 {LiftId}（设备 {DeviceId}）连续 {Count} 次读取失败，放弃本次操作。", unit.LiftId, unit.Device.Id, failures);
                        throw;
                    }
                    _logger.LogDebug(DomainParameter.LogEventId, ex, "提升机 {LiftId}（设备 {DeviceId}）读取失败（第 {Count} 次），稍后重试。", unit.LiftId, unit.Device.Id, failures);
                    await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>shk：用原驱动编码并写给提升机：connection.Write(设备号, driver.EncodeOutput(device, instruction, header))，与旧 AutoSend / 解锁写法一致；instruction 为 null 时是纯标志报文</summary>
        private async Task WriteAsync(Unit unit, DeviceInstruction instruction, InstructionHeader header)
        {
            var frame = await unit.Driver.EncodeOutput(unit.Device, instruction, header).ConfigureAwait(false);
            await unit.Connection.Write(unit.Device.Id, frame).ConfigureAwait(false);
        }

        /// <summary>shk：取下一个内存指令号，范围 NumberMin~NumberMax 循环</summary>
        private static int NextNumber()
        {
            while (true)
            {
                var current = Volatile.Read(ref _number);
                var next = current >= NumberMax ? NumberMin : current + 1;
                if (Interlocked.CompareExchange(ref _number, next, current) == current)
                {
                    return next;
                }
            }
        }
    }
}
