using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Microsoft.Extensions.Logging;
using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 手动复位命令处理程序
    /// </summary>
    public sealed class ManualResetCommandHandler(
        ILogger<ManualResetCommandHandler> logger,  // 日志
        IServiceProvider serviceProvider,           // 服务供应商
        ICommandBus commandBus,                     // 命令总线
        IDeviceRepository deviceRepository,          // 设备仓库
        ICellCommonRepository cellCommonRepository,
        CommonOption com,
        Lifts.ILiftOperator lifts                   // shk：提升机复位转提升机服务（只写头字节，先 0 后 4）
    ) : CommandHandler<ManualResetCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualResetCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                // 获取设备信息
                var device = await deviceRepository.GetDevice(command.Device);
                if (device == null)
                {
                    await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device,
                        cancellationToken: cancellationToken);
                    return;
                }

                //Update KUn 4.0 层间线逻辑有货清除
                var stationCheckStr =  com.GetDictValue("逻辑有货");
                if (stationCheckStr.Contains(command.Device))
                {
                    //清除下逻辑有货
                    await cellCommonRepository.UpdateCellClearLogic(command.Device, false);
                }

                // shk：提升机（2026-12-18 换层重构）：复位只写头字节，先 0 后 4，由提升机服务写，不动 5、6
                if (device.Type == DeviceType.Elevator)
                {
                    var reset = await lifts.ResetAsync(device.Id, cancellationToken);
                    if (!reset.Ok)
                    {
                        await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, reset.Reason, cancellationToken: cancellationToken);
                        return;
                    }
                    logger.LogInformation(DomainParameter.LogEventId, "手动复位提升机：设备【{Device}】（头字节先 0 后 4）。", command.Device);
                    return;
                }

                // 写入下位机（先写 0，1 秒后写 4 复位）
                var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                var connection = (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection);
                var exception = await connection.Write(device.Id, await driver.EncodeOutput(device, null, InstructionHeader.Clear))
                    .ContinueWith(t =>
                    {
                        if (t.Exception == null)
                        {
                            Task.Delay(1000)
                                .ContinueWith(async _ => connection.Write(device.Id, await driver.EncodeOutput(device, null, InstructionHeader.Reset)));
                            return null;
                        }
                        else
                        {
                            return t.Exception;
                        }
                    }, cancellationToken);
                if (exception != null)
                {
                    await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception.InnerException,
                        cancellationToken: cancellationToken);
                    return;
                }
                // 日志
                logger.LogInformation(DomainParameter.LogEventId,
                    "手动复位：设备【{Device}】。",
                    command.Device);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
