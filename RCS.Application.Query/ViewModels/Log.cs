using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 日志信息视图
    /// </summary>
    public sealed class Log
    {
        /// <summary>
        /// 标识
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// 时间
        /// </summary>
        public DateTime Time { get; set; }

        /// <summary>
        /// 操作说明
        /// </summary>
        public string Message { get; set; }

        /// <summary>
        /// 操作者
        /// </summary>
        public User Operator { get; set; }

        /// <summary>
        /// 终端地址
        /// </summary>
        public string IpAddress { get; set; }

        /// <summary>
        /// 请求信息
        /// </summary>
        public string Request { get; set; }

        /// <summary>
        /// 交互数据
        /// </summary>
        public string Data { get; set; }
    }
}
