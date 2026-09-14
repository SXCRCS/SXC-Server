using System;

namespace Kean.Domain.Interface.Events
{
    /// <summary>
    /// 异步输出命令完成时触发的事件
    /// </summary>
    public class AsyncOutputExecutedEvent : IEvent
    {
        /// <summary>
        /// 标识
        /// </summary>
        public int Id { get; set; }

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
        /// 执行记数
        /// </summary>
        public int Executed { get; set; }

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
    }
}
