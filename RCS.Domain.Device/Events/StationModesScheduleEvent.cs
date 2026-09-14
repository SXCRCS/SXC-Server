using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;

namespace Kean.Domain.Device.Events
{
    /// <summary>
    /// 回调安迈接口  告诉他更新站台模式成功
    /// </summary>
    public class StationModesScheduleEvent : IEvent
    {


        public string whArea { get; set; }

       public string stationNode { get; set; }

       public int intOutModel { get; set; }

        /// <summary>
        /// 触发别名
        /// </summary>
        public string EventName { get; set; }

    }
}
