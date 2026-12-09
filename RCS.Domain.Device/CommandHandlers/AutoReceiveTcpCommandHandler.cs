using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Kernel;
using Kean.Domain.Device.Vehicles.Galaxis;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 接收 TCP 设备数据命令处理程序
    /// </summary>
    /// <remarks>
    /// 解码、监控推送、内存状态刷新和心跳应答都在 AutoConnectTcpCommandHandler 的快路完成，这里每帧执行两件事：
    /// 1. 反馈适配：把原驱动解码的 Data 转成内核的规范化状态，投进该车的内核执行器邮箱（只入队、不等处理，不拖住该车的消费循环和下一帧应答）；
    /// 2. 原业务：只在状态变化（Changed）时处理。
    /// TCP 连接归原程序，内核只吃反馈：内核未启动（Kernel:Mode = Off / 启动中 / 重启中）时直接跳过，内核异常不影响原业务。
    /// </remarks>
    public sealed class AutoReceiveTcpCommandHandler(
        ILogger<AutoReceiveTcpCommand> logger,       // 日志
        KernelHost kernelHost                        // 调度内核宿主（单例；会话为空 = 内核未挂载）
    ) : CommandHandler<AutoReceiveTcpCommand>
    {
        /// <summary>
        /// 原驱动 ErrorList 的位号范围：15 字节 × 8 位，编号 = 字节序号 × 8 + 位序号 + 1（与内核 GalaxisCodec.FaultBits 一致）
        /// </summary>
        private const int WarningBytes = 15;

        /// <summary>
        /// 内核推送失败的告警节流（每车 10 秒一条），Handler 每帧新建，所以放静态
        /// </summary>
        private static readonly ConcurrentDictionary<string, long> KernelWarnAt = new(StringComparer.Ordinal);

        /// <summary>
        /// 处理程序
        /// </summary>
        public override Task Handle(AutoReceiveTcpCommand command, CancellationToken cancellationToken)
        {
            if (!command.ValidationResult.IsValid || command.Data == null)
            {
                return Task.CompletedTask;
            }

            // 1. 反馈适配：每帧推给内核（停稳证据要数连续帧、离线按最后收帧时间判定，不能按 Changed 过滤）
            PushToKernel(command.Device, command.Data);

            // 2. 原业务：只在状态变化时处理
            if (command.Changed)
            {
                logger.LogInformation(DomainParameter.LogEventId,
                    "收到穿梭板状态变化：设备【{Device}】，状态【{State}】，载物【{Loaded}】，故障【{Error}】，任务序号【{Instruction}】。",
                    command.Device,
                    command.Data.State,
                    command.Data.Loaded,
                    command.Data.Error,
                    command.Data.Instruction);

                // 穿梭板任务状态与 AutoReceiveFourEvent 的映射（任务完成、解锁货位等）待业务口径确认后再接。
            }
            return Task.CompletedTask;
        }

        /*
         * 反馈适配入口：原驱动 Data → 内核规范化状态 → 该车执行器邮箱。
         * 只在本线程做纯内存映射，投递的是不可变 record，不把 JObject 交给内核线程；异常节流记日志、不外抛
         */
        private void PushToKernel(string device, Data data)
        {
            try
            {
                // 每次现取：内核重启会换会话，未挂载时为空
                var gateway = kernelHost.Session?.Gateway;
                if (gateway == null)
                {
                    return;
                }
                // 内核车号 = 设备 ID（与 GalaxisVehicleLinkProvider 的映射一致）；未登记到网关的车由网关静默丢弃
                if (!int.TryParse(device, out var rmsId))
                {
                    return;
                }
                if (data.State == DeviceState.Offline)
                {
                    gateway.PostOffline(rmsId);
                    return;
                }
                // 规范化（车坐标 → 全局格、故障码表、运行态）用内核的那一份，保证与内核口径一致
                if (gateway.Codec is not GalaxisVehicleCodec codec || data.Raw is not JObject raw)
                {
                    return;
                }
                gateway.PostStatus(rmsId, codec.Normalize(ToGalaxisStatus(raw)));
            }
            catch (Exception ex)
            {
                long now = Environment.TickCount64;
                if (!KernelWarnAt.TryGetValue(device, out var last) || now - last >= 10000)
                {
                    KernelWarnAt[device] = now;
                    logger.LogWarning(DomainParameter.LogEventId, ex, "穿梭板【{Device}】状态推送调度内核失败（10 秒内同车只记一条）。", device);
                }
            }
        }

        /*
         * 原驱动 raw 字段 → 内核 Galaxis 协议字段（字段与帧偏移一一对应，见 FourWayVehicleGalaxisDriver.DecodeInput）。
         * 15 字节告警位由 ErrorList 无损还原；ComponentType / Usage 原驱动不解析，内核规范化也不用，填 0
         */
        private static GalaxisCodec.Status ToGalaxisStatus(JObject raw) => new(
            raw.Value<int>("seqNo"),
            raw.Value<int>("deviceType"),
            raw.Value<int>("deviceNo"),
            raw.Value<int>("taskNo"),
            raw.Value<int>("taskResult"),
            raw.Value<int>("curX"),
            raw.Value<int>("curY"),
            raw.Value<int>("curZ"),
            raw.Value<long>("distance"),
            (uint)raw.Value<long>("curBarcode"),
            raw.Value<int>("carStatus"),
            raw.Value<int>("palletStatus"),
            raw.Value<int>("reserveStatus"),
            raw.Value<int>("driveDirection"),
            raw.Value<int>("hasRack"),
            raw.Value<int>("electric"),
            ToWarnings(raw.Value<string>("ErrorList")),
            0,
            0);

        /*
         * "1;5;40" → 15 字节告警位（位号 n：字节 (n-1)/8、位 (n-1)%8）
         */
        private static byte[] ToWarnings(string errorList)
        {
            var warnings = new byte[WarningBytes];
            if (string.IsNullOrEmpty(errorList))
            {
                return warnings;
            }
            foreach (var item in errorList.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(item, out int n) && n is >= 1 and <= WarningBytes * 8)
                {
                    warnings[(n - 1) / 8] |= (byte)(1 << ((n - 1) % 8));
                }
            }
            return warnings;
        }
    }
}
