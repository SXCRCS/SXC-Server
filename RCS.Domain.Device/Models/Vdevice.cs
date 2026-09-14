using Kean.Domain.Device.Enums;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Device.Models
{
    /// <summary>
    /// 设备 视图查询的
    /// </summary>
    public class Vdevice
    {
        /// <summary>
        /// 设备号
        /// </summary>
        public string Id { get; set; }

        /// <summary>
        /// 设备类型
        /// </summary>
        public DeviceType Type { get; set; }

        /// <summary>
        /// 设备驱动程序
        /// </summary>
        public Type Driver { get; set; }

        /// <summary>
        /// 设备参数
        /// </summary>
        public JObject Parameter { get; set; }

        /// <summary>
        /// 影响路径
        /// </summary>
        public IEnumerable<int> Routes { get; set; }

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
        public DeviceState State { get; set; }

        /// <summary>
        /// 故障码
        /// </summary>
        public int Error { get; set; }

        /// <summary>
        /// 指令
        /// </summary>
        public int Instruction { get; set; }

        /// <summary>
        /// 预约锁
        /// </summary>
        public IEnumerable<int> Locked { get; set; }

        /// <summary>
        /// 实时数据
        /// </summary>
        public JObject Data { get; set; }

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
