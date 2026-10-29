using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 接收 TCP 设备数据命令处理程序
    /// </summary>
    public sealed class AutoReceiveTcpCommandHandler(
        ILogger<AutoReceiveTcpCommand> logger,       // 日志
        IServiceProvider serviceProvider,            // 服务供应商
        INotification notification,                  // 总线通知
        IWcsDevieRepository wcsDevieRepository,      // 设备仓库
        CGetInfo cGetInfo                            // 设备内存状态
    ) : CommandHandler<AutoReceiveTcpCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AutoReceiveTcpCommand command, CancellationToken cancellationToken)
        {
            if (!command.ValidationResult.IsValid)
            {
                return;
            }

            var device = await wcsDevieRepository.GetDevice(command.Device);
            var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
            var data = await driver.DecodeInput(device, command.Data);
            if (data == null)
            {
                logger.LogWarning(DomainParameter.LogEventId,
                    "收到穿梭板的意外消息：设备【{Device}】，内容【{Content}】。",
                    device.DeviceId,
                    command.Data == null ? null : string.Join(',', command.Data.Select(i => $"0x{i:X2}")));
                return;
            }

            byte[] ack = null;
            if (data.ContainsKey("ack"))
            {
                ack = data.Value<byte[]>("ack");
                data.Remove("ack");
            }

            var intDevice = Convert.ToInt32(command.Device);
            var devinfo = cGetInfo.GetDeviceInfo(intDevice);
            bool changed = false;
            if (devinfo != null)
            {
                var raw = data.Raw;
                var previous = devinfo.ValuePre;
                changed = previous == null || raw.Properties()
                    .Where(p => p.Name != "HeartBeat")
                    .Any(p => !JToken.DeepEquals(p.Value, previous[p.Name]));
                int bay = raw.Value<int>("curX");
                int row = raw.Value<int>("curY");
                int tier = raw.Value<int>("curZ");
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

                // 穿梭板任务状态与 AutoReceiveFourEvent 的映射（任务完成、解锁货位等）待业务口径确认后再接。
            }
            else
            {
                logger.LogWarning(DomainParameter.LogEventId, "穿梭板【{Device}】在内存设备表中不存在，跳过状态刷新。", intDevice);
            }

            if (notification.Count == 0 && ack != null)
            {
                Output(nameof(command.Acknowledgment), ack);
            }

            if (changed)
            {
                logger.LogInformation(DomainParameter.LogEventId,
                    "收到穿梭板状态变化：设备【{Device}】，状态【{State}】，载物【{Loaded}】，故障【{Error}】，任务序号【{Instruction}】。",
                    device.DeviceId,
                    data.State,
                    data.Loaded,
                    data.Error,
                    data.Instruction);
            }
        }
    }
}
