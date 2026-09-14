using Newtonsoft.Json.Linq;
using System;

namespace Kean.Domain.Device.Models
{
    /// <summary>
    /// 触发
    /// </summary>
    public class Trigger
    {
        /// <summary>
        /// 标识
        /// </summary>
        public int Id { get; set; }


        public int requestTaskType { get; set; }

        /// <summary>
        /// 库房
        /// </summary>
        public int Warehouse { get; set; }

        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// 参数
        /// </summary>
        public JObject Parameter { get; set; }

        /// <summary>
        /// 时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }
    }
}
