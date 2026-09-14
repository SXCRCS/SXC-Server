using System;

namespace Kean.Domain.App.Commands
{
    /// <summary>
    /// 写系统日志命令
    /// </summary>
    public class WriteLogCommand : ICommand
    {
        /// <summary>
        /// 时间
        /// </summary>
        public DateTime Time { get; set; }

        /// <summary>
        /// 内容
        /// </summary>
        public string Message { get; set; }

        /// <summary>
        /// 身份
        /// </summary>
        public int? Identity { get; set; }

        /// <summary>
        /// 地址
        /// </summary>
        public string Ip { get; set; }

        /// <summary>
        /// 请求
        /// </summary>
        public string Request { get; set; }

        /// <summary>
        /// 数据
        /// </summary>
        public string Data { get; set; }
    }
}
