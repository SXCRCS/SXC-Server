using Kean.Domain.Device.Enums;
using System;

namespace Kean.Domain.Device.Models
{
    /// <summary>
    /// 指令
    /// </summary>
    public class Instruction
    {
        /// <summary>
        /// 标识 TASK_ID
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
        /// 指令参数
        /// </summary>
        public string Parameters { get; set; }

        /// <summary>
        /// 相关路径
        /// </summary>
        public int Route { get; set; }

        /// <summary>
        /// 指令号 TASK_NUMBER
        /// </summary>
        public int Number { get; set; }

        /// <summary>
        /// 指令状态
        /// </summary>
        public InstructionState State { get; set; }

        /// <summary>
        /// 时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }

        /// <summary>
        /// 调度小任务号
        /// </summary>
        public int  Instruction_No { get; set; }


        /// <summary>
        /// 发送的设备号
        /// </summary>
        public int deviceIndex { get; set; }

        /// <summary>
        /// 发送命令
        /// </summary>
        public int Command { get; set; }


        /// <summary>
        /// 提前检测
        /// </summary>
        public int Detect { get; set; }


        /// <summary>
        /// 发送次数
        /// </summary>
        public int sendCount { get; set; }

        /// <summary>
        /// 提示信息
        /// </summary>
        public string  remark { get; set; }



        /// <summary>
        /// 错误信息
        /// </summary>
        public string  errorInformation { get; set; }

        /// <summary>
        ///当前位置
        /// </summary>
        public string  currentLocation { get; set; }


        /// <summary>
        /// 反馈
        /// </summary>
        public DateTime? Feedback { get; set; }
    }
}
