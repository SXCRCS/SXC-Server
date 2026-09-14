using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;

namespace Kean.Domain.Device.Events
{
    /// <summary>
    /// 大任务的切点事件
    /// </summary>
    public class RmsTaskScheduleEvent : IEvent
    {


        public RMSTasks task { get; set; }


        /// <summary>
        /// 车状态修改
        /// </summary>
        public int UpdateStatus { get; set; }
        public Rms_vehicles Vehicale { get; set; }


        public string  CurrentCell { get; set; }


        /// <summary>
        /// 触发别名
        /// </summary>
        public string EventName { get; set; }

    }
}
