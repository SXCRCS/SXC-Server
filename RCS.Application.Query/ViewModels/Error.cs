using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 故障信息视图
    /// </summary>
    public sealed class Error
    {
        /// <summary>
        /// 标识
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// 故障码
        /// </summary>
        public int Code { get; set; }

        /// <summary>
        /// 发生时间
        /// </summary>
        public DateTime StartTime { get; set; }

        /// <summary>
        /// 消除时间
        /// </summary>
        public DateTime EndTime { get; set; }

        /// <summary>
        /// 持续时长
        /// </summary>
        public int Duration { get; set; }
    }
}
