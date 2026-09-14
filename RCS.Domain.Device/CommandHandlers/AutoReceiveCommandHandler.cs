using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 接收数据命令处理程序
    /// </summary>
    public sealed class AutoReceiveCommandHandler(
        ILogger<AutoReceiveCommandHandler> logger,  // 日志
        IServiceProvider serviceProvider,           // 服务供应商
        ICommandBus commandBus,                     // 命令总线
        INotification notification,                 // 总线通知
        IDeviceRepository deviceRepository          // 设备仓库
    ) : CommandHandler<AutoReceiveCommand>
    {
        /// <summary>
        /// 处理程序
        /// 输送机部分订阅  =》用驱动取不同设备类型
        /// 
        /// </summary>
        public override async Task Handle(AutoReceiveCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var timestamp = DateTime.Now;
                // 解析数据
                var device = await deviceRepository.GetDevice(command.Device);
                var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);


                //创建西门子订阅取出当前PLC中的值 取不到值 把数据库表中的当前值赋值 
                var data = command.Data != null ? await driver.DecodeInput(device, command.Data) :
                    new Data
                    {
                        Raw = device.Data,
                        Loaded = device.Loaded,
                        State = DeviceState.Offline,
                        Error = device.Error,
                        Instruction = device.Instruction
                    };

                //X2 是十六进制   0x01,0x03,0x0A,0xFF,0x7F  后两位变成这样
                //格式 作用
                //:X2 两位大写十六进制
                //:x2 两位小写十六进制
                //:D2 十进制补零
                //:F2 保留小数
                //:N0 千分位
                //:yyyy - MM - dd HH: mm: ss.fff 完整时间 +毫秒
                //,-15 / ,8   左右对齐排版
                if (data == null)
                {
                    logger.LogWarning(DomainParameter.LogEventId,
                        "收到下位机的意外消息：设备【{Device}】，内容【{Content}】。",
                        device.Id,
                        string.Join(',', command.Data.Select(i => $"0x{i:X2}")));
                }
                else
                {
                    byte[] ack = null;
                    //驱动中写的有某些人有特权  可以在结束解析状态后附带应答  
                    if (data.ContainsKey("ack"))
                    {
                        ack = data.Value<byte[]>("ack");
                        data.Remove("ack");
                    }
                    // 刷新状态
                    data.Loaded ??= device.Loaded;
                    data.State ??= device.State;
                    data.Error ??= device.Error;
                    data.Instruction ??= device.Instruction;


                    //更新 T_DEVICE_MAIN  异常时直接用异常发生的时间更新  正常是当前方法进入的时间
                    await deviceRepository.RefreshDevice(command.Device, data, (data.State != device.State || (data.State == DeviceState.Error && data.Error != device.Error)) ? timestamp : null);

                    //if (device.Id == "15102")
                    //{
                    //    string kk = "";
                    //}

                    // 其他要做的业务逻辑推出去并发  或者 控制顺序 都可以  但是都是在当前scope 
                    await commandBus.Trigger(new AutoReceiveSuccessEvent
                    {
                        Device = device,
                        Driver = driver,
                        Loaded = data.Loaded,
                        State = data.State,
                        Error = data.Error,
                        Instruction = data.Instruction,
                        Data = data.Raw,
                        Timestamp = timestamp
                    }, cancellationToken);

                    if (notification.Count == 0)
                    {

                        var kind =   data.Raw.Value<int>("kind");
                         var flag =   data.Raw.Value<int>("flag");
                        //7-scancer
                        if ((ack != null && data.State == DeviceState.Finished) || (kind==7&& flag ==1))
                        {
                            //var a = command.Acknowledgment;
                            Output(nameof(command.Acknowledgment), ack);
                           logger.LogInformation(1, "WCS设备写应答****接受状态****" + ack[0].ToString()+"****状态****"+ data.State.ToString());
                        }
                        if (data.State != device.State)
                        {
                            logger.LogInformation(DomainParameter.LogEventId,
                                "收到下位机消息：设备【{Device}】，状态【{State0} -> {State1}】，载物【{Loaded}】，故障【{Error}】，指令号【{Instruction}】。",
                                device.Id,
                                device.State,
                                data.State,
                                data.Loaded,
                                data.Error,
                                data.Instruction);
                        }
                    }
                }
            }
        }
    }
}
