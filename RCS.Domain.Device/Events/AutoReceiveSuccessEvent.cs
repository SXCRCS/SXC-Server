using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Newtonsoft.Json.Linq;
using System;

namespace Kean.Domain.Device.Events
{
    /// <summary>
    /// 接收数据命令处理成功时触发的事件
    /// </summary>
    public class AutoReceiveSuccessEvent : IEvent
    {
        /// <summary>
        /// 设备（含旧状态）  数据库表 当前行的信息
        /// </summary>
        public Models.Device Device { get; set; }

        /// <summary>
        /// 驱动
        /// </summary>
        public IDriver Driver { get; set; }

        /// <summary>
        /// 负载量
        /// </summary>
        public int? Loaded { get; set; }

        /// <summary>
        /// 设备状态   订阅上来的状态
        /// </summary>
        public DeviceState? State { get; set; }

        /// <summary>
        /// 状态或指令号变了。断线会漏掉中间的状态，可能直接从“上一条完成”跳到“下一条完成”，只看状态会漏
        /// </summary>
        public bool Changed => State != Device.State || Instruction != Device.Instruction;

        /// <summary>
        /// 故障码
        /// </summary>
        public long? Error { get; set; }

        /// <summary>
        /// 指令
        /// </summary>
        public int? Instruction { get; set; }

        /// <summary>
        /// 数据
        /// </summary>
        public JObject Data { get; set; }

        /// <summary>
        /// 时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }
    }
}
