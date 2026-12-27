using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 设备信息视图
    /// </summary>
    public sealed class Device
    {
        /// <summary>
        /// 设备号
        /// </summary>
        public string Id { get; set; }

        /// <summary>
        /// 设备类型
        /// </summary>
        public string Type { get; set; }

        /// <summary>
        /// 设备驱动程序
        /// </summary>
        public string Driver { get; set; }

        /// <summary>
        /// 设备参数
        /// </summary>
        public string Parameter { get; set; }

        /// <summary>
        /// 影响路径
        /// </summary>
        public string Routes { get; set; }

        /// <summary>
        /// 容量
        /// </summary>
        public int Capacity { get; set; }

        /// <summary>
        /// 负载量
        /// </summary>
        public int Loaded { get; set; }

        /// <summary>
        /// 设备状态
        /// </summary>
        public string State { get; set; }

        /// <summary>
        /// 故障码
        /// </summary>
        public long Error { get; set; }

        /// <summary>
        /// 指令
        /// </summary>
        public int Instruction { get; set; }

        /// <summary>
        /// 预约锁
        /// </summary>
        public string Locked { get; set; }

        /// <summary>
        /// 实时数据
        /// </summary>
        public string Data { get; set; }

        /// <summary>
        /// 是否可用
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// 状态时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }
    }
}
