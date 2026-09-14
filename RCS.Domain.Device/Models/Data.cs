using Kean.Domain.Device.Enums;
using Newtonsoft.Json.Linq;
using System;

namespace Kean.Domain.Device.Models
{
    /// <summary>
    /// 数据
    /// </summary>
    public class Data : JObject
    {
        /// <summary>
        /// 负载量
        /// </summary>
        public int? Loaded
        {
            get => Value<int?>("loaded");
            set => this["loaded"] = value;
        }

        /// <summary>
        /// 设备状态
        /// </summary>
        public DeviceState? State
        {
            get => Enum.TryParse<DeviceState>(Value<string>("state"), out var e) ? e : null;
            set => this["state"] = value.ToString();
        }

        /// <summary>
        /// 故障码
        /// </summary>
        public long? Error
        {
            get => Value<long?>("error");
            set => this["error"] = value;
        }

        /// <summary>
        /// 指令
        /// </summary>
        public int? Instruction
        {
            get => Value<int?>("instruction");
            set => this["instruction"] = value;
        }

        /// <summary>
        /// 原始内容
        /// </summary>
        public JObject Raw
        {
            get => this["raw"] as JObject;
            set => this["raw"] = value;
        }
    }
}
