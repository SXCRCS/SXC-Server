using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// TCP 设备连接命令处理程序
    /// </summary>
    /// <remarks>
    /// 设备参数（T_DEVICE_MAIN.DEVICE_PARAMS）的 connection 等于连接类型的设备，都归这一个连接管理。
    /// 每帧走快路：解码一次、推送监控、刷新内存状态、立即回 ack，不访问数据库；
    /// 然后每帧建独立 scope 执行 AutoReceiveTcpCommand（带 Changed）：Handler 每帧把状态推给调度内核（只入队），原业务只在状态变化时处理。
    /// 连接断开时也执行一次 AutoReceiveTcpCommand（State = Offline），让内核立即判离线。
    /// </remarks>
    public sealed class AutoConnectTcpCommandHandler(
        ILogger<AutoConnectTcpCommandHandler> logger, // 日志
        IServiceProvider serviceProvider,           // 服务供应商
        ICommandBus commandBus,                     // 命令总线
        ISocketConnection socketConnection,         // 监控连接
        IWcsDevieRepository wcsDevieRepository,     // 设备仓库
        CGetInfo cGetInfo,                          // 设备内存状态
        IKernelVehicleFeed kernelFeed               // 调度内核上行反馈（进程级单例，只入队不阻塞）
    ) : CommandHandler<AutoConnectTcpCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoConnectTcpCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                //connection  => GalaxisTcpConnection
                var device = (await wcsDevieRepository.GetDevices())
                    .Where(d => d.Parameter?.Value<string>("connection") == command.ConnectionType)
                    .ToDictionary(d => d.DeviceId.ToString(), d => d);
                var driver = device.Values.DistinctBy(d => d.Driver).ToDictionary(d => d.Driver, d => Factory.CreateDriverInstance(d.Driver, serviceProvider));
                var connection = serviceProvider.GetRequiredService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{command.ConnectionType}")) as GalaxisTcpConnection;
                connection.Device = device;
                connection.DataChannel = async (de, da) =>
                {
                    // 在线数据由 DataHandler 解码后推送，这里只负责离线通知，避免同一帧解码两次。
                    if (da == null)
                    {
                        var offline = new Data { State = DeviceState.Offline };
                        try
                        {
                            await socketConnection.Broadcast(de, offline);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(DomainParameter.LogEventId, ex, "推送穿梭板【{Device}】离线状态失败。", de);
                        }
                        // 离线直接推给内核（与状态帧同在消费循环上，顺序不乱），并触发状态变化命令
                        if (int.TryParse(de, out var rmsId))
                        {
                            kernelFeed.PostOffline(rmsId);
                        }
                        await ExecuteReceive(de, offline, changed: true);
                    }
                };
                connection.DataHandler = async (de, da) =>
                {
                    // 快路：每帧都走，只用连接建立时缓存的设备和驱动，纯内存处理。
                    var data = await driver[device[de].Driver].DecodeInput(device[de], da);
                    if (data == null)
                    {
                        logger.LogWarning(DomainParameter.LogEventId,
                            "收到穿梭板的意外消息：设备【{Device}】，内容【{Content}】。",
                            de,
                            string.Join(',', da.Select(i => $"0x{i:X2}")));
                        return null;
                    }

                    var ack = data.Value<byte[]>("ack");
                    data.Remove("ack");
                    try
                    {
                        await socketConnection.Broadcast(de, data);
                    }
                    catch (Exception ex)
                    {
                        // 监控推送单独容错，不能阻断后面的心跳回包和业务处理。
                        logger.LogError(DomainParameter.LogEventId, ex, "推送穿梭板【{Device}】状态失败。", de);
                    }

                    var changed = Refresh(de, data);

                    // 先回 ack 再做业务：心跳应答只取决于报文本身，不能被慢路的数据库处理拖住。
                    if (ack != null)
                    {
                        try
                        {
                            await connection.Write(de, ack);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(DomainParameter.LogEventId, ex, "穿梭板【{Device}】心跳应答发送失败。", de);
                        }
                    }

                    // 1. 快路直投调度内核（单例路由器 → 该车邮箱，不建 Scope / 不走 MediatR / 不经 JObject 二次转换）
                    if (int.TryParse(de, out var rmsId))
                    {
                        kernelFeed.PostRawFrame(rmsId, da);
                    }

                    // 2. 仅状态真正变化时才建 Scope 走命令总线处理业务日志 / 事件
                    if (changed)
                    {
                        await ExecuteReceive(de, data, changed: true);
                    }

                    // 应答已在上面发出，不再交给连接层回写。
                    return null;
                };
                Output(nameof(command.DeviceConnection), connection);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }

        /*
         * 执行 AutoReceiveTcpCommand。多台车并发消费，每次单独建 scope，避免 scoped CommandBus/Notification 互相污染；
         * 异常只记日志，不影响该车后续帧
         */
        private async Task ExecuteReceive(string device, Data data, bool changed)
        {
            try
            {
                using var scope = serviceProvider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ICommandBus>().Execute(new AutoReceiveTcpCommand
                {
                    Device = device,
                    Data = data,
                    Changed = changed
                });
            }
            catch (Exception ex)
            {
                logger.LogError(DomainParameter.LogEventId, ex, "处理穿梭板【{Device}】接收命令失败。", device);
            }
        }

        /*
         * 用解码后的心跳刷新内存中的车辆状态，返回除心跳序号外是否有字段变化
         * shk：seqNo 与 HeartBeat 同值、每帧都变，两者都要排除，否则 changed 恒为 true
         */
        private bool Refresh(string device, Data data)
        {
            var devinfo = cGetInfo.GetDeviceInfo(Convert.ToInt32(device));
            if (devinfo == null)
            {
                logger.LogWarning(DomainParameter.LogEventId, "穿梭板【{Device}】在内存设备表中不存在，跳过状态刷新。", device);
                return false;
            }

            var raw = data.Raw;
            var previous = devinfo.ValuePre;
            bool changed = previous == null || raw.Properties()
                .Where(p => p.Name != "HeartBeat" && p.Name != "seqNo")
                .Any(p => !JToken.DeepEquals(p.Value, previous[p.Name]));
            int bay = raw.Value<int?>("Bay") ?? raw.Value<int>("curX");
            int row = raw.Value<int?>("Row") ?? raw.Value<int>("curY");
            int tier = raw.Value<int?>("Tier") ?? raw.Value<int>("curZ");
            int electric = raw.Value<int>("electric");
            int hasRack = raw.Value<int>("hasRack");
            int carStatus = raw.Value<int>("carStatus");
            int driveDirection = raw.Value<int>("driveDirection");
            bool hasError = data.Error.GetValueOrDefault() != 0;

            devinfo.Bay = bay;
            devinfo.Row = row;
            devinfo.Tier = tier;
            devinfo.CurrentLocal = $"{tier:D2}-{bay:D2}-{row:D2}";
            devinfo.BatteryStatus = electric;
            devinfo.SplitByte_0 = hasRack == 0 ? 1 : 0;
            devinfo.handStatus = carStatus == 6 ? 0 : 1;
            devinfo.FaultState = hasError ? 0 : 1;
            devinfo.MotionStatus = driveDirection != 0 ? 1 : 0;
            devinfo.ChargeStatus = carStatus == 3 ? 1 : 0;
            devinfo.TaskID = raw.Value<int>("taskNo");
            devinfo.FaultCodeList = raw.Value<string>("ErrorList");
            devinfo.ValuePre = raw;
            cGetInfo.SetDeviceInfo(devinfo);
            return changed;
        }
    }
}
