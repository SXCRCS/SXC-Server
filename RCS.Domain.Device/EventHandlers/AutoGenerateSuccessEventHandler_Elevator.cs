using Kean.Domain.Device.Events;
using Kean.Domain.Device.Repositories;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 生成指令命令处理成功时，处理提升机相关
    /// Update 存在当前提升机任务 时候 对应提升机权重加大,选出库数最小那个
    /// </summary>
    public sealed class AutoGenerateSuccessEventHandler_Elevator(
        IDeviceRepository deviceRepository  // 设备仓库
    ) : EventHandler<AutoGenerateSuccessEvent>
    {
        /// <summary>
        /// 处理程序 uPdate KUn 3.0 提升机占用系数
        /// 思路 写起点是当前起点  终点是提升机后面的输送机
        /// 100% 测试过
        /// </summary>
        public override async Task Handle(AutoGenerateSuccessEvent @event, CancellationToken cancellationToken)
        {
            bool sKUn = false;
            var elevator = new List<string>();

            //小路径起点终点
            if (@event.Instructions.Any(i =>(i.Original, i.DestinationDevice) is(("12002" or "12005" or "12010" or "12013"), ("12024" or "22001" or "32001"))))
            {
                elevator.Add("15001");
            }

            if (@event.Instructions.Any(i => (i.Original, i.DestinationDevice) is (("12002" or "12005" or "12010" or "12013"), ("12029" or "22002" or "32002"))))
            {
                elevator.Add("15002");
            }

            //出库层间线
            if (@event.Instructions.Any(i => i.Original is "12114" or "22101" or "32101"))
            {
                elevator.Add("15101");
            }

            if (@event.Instructions.Any(i => i.OriginalDevice is "12113" or "22101" or "32201"))
            {
                elevator.Add("15201");
            }



            //if (@event.Instructions.Any(i => i.OriginalDevice == "12114" || i.OriginalDevice == "12106"))
            //if (@event.Instructions.Any(i => i.OriginalDevice == "12114" ))
            //{
            //    elevator.Add("15101");
            //}
            //if (@event.Instructions.Any(i => i.OriginalDevice == "12116"))
            //{
            //    elevator.Add("15102");
            //}
            //if (@event.Instructions.Any(i => i.DestinationDevice == "22111" || i.DestinationDevice == "22117"))
            //{
            //    elevator.Add("15103");
            //}

            if (sKUn)
            {
                foreach (var item in elevator)
                {
                    foreach (var route in await deviceRepository.GetRoutes(item))
                    {
                        await deviceRepository.LoadRoute(route.Id, 1);
                    }
                }
            }
           
        }
    }
}
