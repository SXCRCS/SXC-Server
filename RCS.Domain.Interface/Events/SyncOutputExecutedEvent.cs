using System;

namespace Kean.Domain.Interface.Events
{
    /// <summary>
    /// 同步输出命令完成时触发的事件
    /// </summary>
    public class SyncOutputExecutedEvent : IEvent
    {
        /// <summary>
        /// 作用域
        /// </summary>
        public string Scope { get; set; }

        /// <summary>
        /// 功能码
        /// </summary>
        public string Function { get; set; }

        /// <summary>
        /// 唯一标识
        /// </summary>
        public string Unique { get; set; }

        /// <summary>
        /// 数据
        /// </summary>
        public object Data { get; set; }

        /// <summary>
        /// 完整报文
        /// </summary>
        public string Message { get; set; }

        /// <summary>
        /// 结果
        /// </summary>
        public bool Result { get; set; }

        /// <summary>
        /// 备注
        /// </summary>
        public string Remark { get; set; }

        /// <summary>
        /// 时间戳
        /// </summary>
        public DateTime Timestamp { get; set; }

        /// <summary>
        /// 应答
        /// </summary>
        public object Response { get; set; }
    }
}
