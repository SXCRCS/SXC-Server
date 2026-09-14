using Kean.Domain.Device.Enums;
using System;

namespace Kean.Domain.Device.Events
{
    /// <summary>
    /// 发送指令命令执行时触发的事件
    /// </summary>
    public class AutoSendExecutingEvent : IEvent
    {
        /// <summary>
        /// 指令
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// 任务号
        /// </summary>
        public int Task { get; set; }

        /// <summary>
        /// 载具条码
        /// </summary>
        public string Barcode { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int Priority { get; set; }

        /// <summary>
        /// 指令序号
        /// </summary>
        public int Index { get; set; }

        /// <summary>
        /// 指令类型
        /// </summary>
        public InstructionType Type { get; set; }

        /// <summary>
        /// 指令起点
        /// </summary>
        public string Original { get; set; }

        /// <summary>
        /// 起点设备
        /// </summary>
        public string OriginalDevice { get; set; }

        /// <summary>
        /// 起点坐标
        /// </summary>
        public string OriginalCoordinate { get; set; }

        /// <summary>
        /// 指令终点
        /// </summary>
        public string Destination { get; set; }

        /// <summary>
        /// 终点设备
        /// </summary>
        public string DestinationDevice { get; set; }

        /// <summary>
        /// 终点坐标
        /// </summary>
        public string DestinationCoordinate { get; set; }

        /// <summary>
        /// 相关路径
        /// </summary>
        public int Route { get; set; }

        /// <summary>
        /// 指令状态
        /// </summary>
        public InstructionState State { get; set; }

        /// <summary>
        /// 时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }
    }
}
