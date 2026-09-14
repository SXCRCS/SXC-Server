using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Device.Events
{
    /// <summary>
    /// 发送指令命令处理成功时触发的事件
    /// </summary>
    public class AutoReceiveFourEvent : IEvent
    {


        public List<Rms_instructions> instr { get; set; }

        public Rms_vehicles rms_Vehicles { get; set; }


        /// <summary>
        /// 当前上报的小任务号
        /// </summary>
        public int CommandID { get; set; }
       public string CurrentLocal { get; set; }
       public string oldlastRequestKey { get; set; }
       public string lastKey { get; set; }


       public string strCurrentCell { get; set; }

       /// <summary>
       ///缓存任务状态
       /// </summary>
       public int BufferCommandState { get; set; }


       public int intFaultStatus { get; set; }

       public int intFaultCode1 { get; set; }

       public int intFaultCode2 { get; set; }

        /// <summary>
        /// 任务状态
        /// </summary>
        public int CommandState { get; set; }
        public int BufferCommandID { get; set; }

        public int intOldCommandState { get; set; }

        public int intDevice { get; set; }
        public int TaskID { get; set; }
        public int SplitByte_0 { get; set; }


        /// <summary>
        /// 1 -c 0 - none
        /// </summary>
        public int ChargeStatus { get; set; }
        /// <summary>
        /// 当前层
        /// </summary>
        public int Tier { get; set; }

        /// <summary>
        /// 电量
        /// </summary>
        public int BatteryStatus { get; set; }

        /// <summary>
        /// 满电标识 0 未满电  1 满电
        /// </summary>
        public int FullBattery { get; set; }


        /// <summary>
        /// 触发别名
        /// </summary>
        public string EventName { get; set; }

        public WCSCELL CurTotalH { get; set; }


        public string FaulteTotal { get; set; }

        public string FaulteOld { get; set; }

    }
}
