using System;
using System.Threading.Tasks;

namespace Kean.Domain.App.Repositories
{
    /// <summary>
    /// 表示日志仓库
    /// </summary>
    public interface ILogRepository
    {
        /// <summary>
        /// 写日志
        /// </summary>
        /// <param name="time">时间</param>
        /// <param name="message">日志内容</param>
        /// <param name="identity">身份</param>
        /// <param name="ip">终端地址</param>
        /// <param name="request">请求信息</param>
        /// <param name="data">请求数据</param>
        Task Write(DateTime time, string message, int? identity, string ip, string request, string data);
    }
}
