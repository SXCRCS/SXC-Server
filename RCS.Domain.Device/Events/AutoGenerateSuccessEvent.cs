using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Device.Events
{
    /// <summary>
    /// 生成指令命令处理成功时触发的事件
    /// </summary>
    public class AutoGenerateSuccessEvent : IEvent
    {
        /// <summary>
        /// 任务号
        /// </summary>
        public int Task { get; set; }

        /// <summary>
        /// 载具条码
        /// </summary>
        public string Barcode { get; set; }

        /// <summary>
        /// 任务起点（编码 + 设备号）
        /// </summary>
        public KeyValuePair<string, string> Original { get; set; }

        /// <summary>
        /// 任务终点（编码 + 设备号）
        /// </summary>
        public KeyValuePair<string, string> Destination { get; set; }

        /// <summary>
        /// 指令
        /// </summary>
        public IEnumerable<Instruction> Instructions { get; set; }

        /// <summary>
        /// 时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }
    }
}
