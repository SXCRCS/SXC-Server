using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Repositories;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，更新路径状态
    /// </summary>
    [EventHandlerIndex(10)]
    public sealed class AutoReceiveSuccessEventHandler_Route(
        IDeviceRepository deviceRepository              // 设备仓库
    ) : EventHandler<AutoReceiveSuccessEvent>
    {
        /// <summary>
        /// 处理程序
        /// Update KUn 2.0 更新路径状态  同时 调整权重
        /// 设备状态恢复启用   路径不健康更新
        /// main 表 的 DEVICE_ROUTES 字段  起点终点都要填 
        /// 元婴修士 ook 100%
        /// </summary>
        public override async Task Handle(AutoReceiveSuccessEvent @event, CancellationToken cancellationToken)
        {
            //if (@event != null)
            //{
            //    if (@event.Device.Id == "15102")
            //    {
            //        string kk = "";
            //    }
            
            //}

            // 更新状态  路径表中配置了当前路径  @event.Device.Routes.Any()  多此一举  防御性编程 
            //当前状态 和 数据库的状态 不一致 就进
            //1.先 更新路径状态
            if (@event.Device.Routes.Any() && @event.State != @event.Device.State)
            {
                //订阅上来的 状态 
                switch (@event.State)
                {

                    case DeviceState.Idle:
                    case DeviceState.Running:
                    case DeviceState.Finished:
                        // 当设备由不良状态转为当前状态时，可能改变路径健康状态
                        if (@event.Device.State == DeviceState.Error || @event.Device.State == DeviceState.Offline)
                        {
                            // 还在报警、离线的设备影响着哪些路径（现查，不缓存：停用着的路径启用后也要能恢复）
                            var broken = (await deviceRepository.GetDevices(DeviceState.Error, DeviceState.Offline))
                                .SelectMany(d => d.Routes).ToHashSet();
                            foreach (var item in @event.Device.Routes)
                            {
                                var route = await deviceRepository.GetRoute(item);
                                // 当路径所有设备节点均无故障时，路径变为健康状态
                                if (route?.Healthy == false && !broken.Contains(item))
                                {
                                    //路径不健康了 权重会变大
                                    await deviceRepository.UpdateRoute(item, true, @event.Device.Id, "recovered", null);
                                }
                            }
                        }
                        // 指令完成时减路径负载在 InstructionSteps.CompleteAsync 里，和放行下一段一起做
                        break;
                    case DeviceState.Error:
                    case DeviceState.Offline:
                        // 当设备转为报警或离线状态时，关联路径将变为不健康状态
                        if (@event.Device.State != DeviceState.Error && @event.Device.State != DeviceState.Offline)
                        {
                            var healthState = @event.State == DeviceState.Error ? "fault" : "offline";
                            int? errCode = @event.State == DeviceState.Error && @event.Error is > 0 ? (int)@event.Error.Value : null;
                            foreach (var item in @event.Device.Routes)
                            {
                                await deviceRepository.UpdateRoute(item, false, @event.Device.Id, healthState, errCode);
                            }
                        }
                        break;
                }
            }
        }
    }
}
