using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;

namespace Kean.Domain.Device.Events
{
    /// <summary>
    /// 发送指令命令处理成功时触发的事件
    /// </summary>
    public class RmsInstructionsScheduleEvent : IEvent
    {


        public Rms_instructions instr { get; set; }

        /// <summary>
        /// 直行+直行标识
        /// </summary>
        public bool ForwardAndForward { get; set; }

        /// <summary>
        /// 发送生成的任务号
        /// </summary>
       public int intInstructionNoSend { get; set; }

       /// <summary>
       /// 更新货位
       /// </summary>
       public string current_cell { get; set; }

       public string willLockCell { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int DeviceNo { get; set; }


        /// <summary>
        /// 触发别名
        /// </summary>
        public string EventName { get; set; }

    }
}
