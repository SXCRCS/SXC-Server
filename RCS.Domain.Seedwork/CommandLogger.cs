using Microsoft.Extensions.Logging;

namespace Kean.Domain
{
    /// <summary>
    /// 命令日志
    /// </summary>
    public sealed class CommandLogger
    {
        /// <summary>
        /// 初始化 Kean.Domain.CommandLogger 类的新实例
        /// </summary>
        /// <param name="message">日志内容</param>
        /// <param name="args">日志参数</param>
        public CommandLogger(string message, params object[] args)
        {
            Message = message;
            Args = args;
        }

        /// <summary>
        /// 初始化 Kean.Domain.CommandLogger 类的新实例
        /// </summary>
        /// <param name="eventId">日志 ID</param>
        /// <param name="message">日志内容</param>
        /// <param name="args">日志参数</param>
        public CommandLogger(EventId eventId, string message, params object[] args)
        {
            EventId = eventId;
            Message = message;
            Args = args;
        }

        /// <summary>
        /// 日志 ID
        /// </summary>
        public EventId EventId { get; set; }

        /// <summary>
        /// 日志内容
        /// </summary>
        public string Message {  get; set; }

        /// <summary>
        /// 日志参数
        /// </summary>
        public object[] Args { get; set; }
    }
}
