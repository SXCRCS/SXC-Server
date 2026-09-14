using System;
using System.Threading.Tasks;

namespace Kean.Application.Command.Interfaces
{
    /// <summary>
    /// 表示应用程序服务
    /// </summary>
    public interface IAppService
    {
        /// <summary>
        /// 初始化系统参数
        /// </summary>
        Task InitParam();

        /// <summary>
        /// 初始化黑名单
        /// </summary>
        Task InitBlacklist();

        /// <summary>
        /// 设置系统参数
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        /// <returns>失败信息</returns>
        Task<ViewModels.Failure> SetParam(string key, string value);

        /// <summary>
        /// 记录系统日志
        /// </summary>
        /// <param name="time">时间</param>
        /// <param name="message">内容</param>
        /// <param name="identity">身份</param>
        /// <param name="ip">终端地址</param>
        /// <param name="request">请求信息</param>
        /// <param name="data">请求数据</param>
        Task WriteLog(DateTime time, string message, int? identity, string ip, string request, string data);
    }
}
