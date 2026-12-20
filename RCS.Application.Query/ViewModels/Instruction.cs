using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 指令视图
    /// </summary>
    public sealed class Instruction
    {
        /// <summary>
        /// 标识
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
        public string Type { get; set; }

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
        /// 指令号
        /// </summary>
        public int Number { get; set; }

        /// <summary>
        /// 指令状态
        /// </summary>
        public string State { get; set; }

        /// <summary>
        /// 错误信息
        /// </summary>
        public string Error { get; set; }

        /// <summary>
        /// 生成时间
        /// </summary>
        public DateTime GeneratedTime { get; set; }

        /// <summary>
        /// 开始时间
        /// </summary>
        public DateTime? StartedTime { get; set; }

        /// <summary>
        /// 完成时间
        /// </summary>
        public DateTime? CompletedTime { get; set; }

        public string CurrenLocation { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime CreateTime { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime UpdateTime { get; set; }

        /// <summary>
        /// 发送次数
        /// </summary>
        public int SendCount { get; set; }

        /// <summary>
        /// 备注
        /// </summary>
        public string Remark { get; set; }
    }
}
