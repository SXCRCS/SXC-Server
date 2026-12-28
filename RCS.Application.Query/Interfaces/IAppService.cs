using Kean.Application.Query.ViewModels;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces
{
    /// <summary>
    /// 表示应用程序查询服务
    /// </summary>
    public interface IAppService
    {
        /// <summary>
        /// 在黑名单中按地址查询结果
        /// </summary>
        /// <param name="address">地址</param>
        /// <returns>查询结果</returns>
        Task<Blacklist> GetBlacklist(string address);

        /// <summary>
        /// 获取系统参数
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>值</returns>
        Task<string> GetParam(string key);

        /// <summary>
        /// 获取页面能改的系统参数，和修改用同一条规则（PARAM_VALID 不为空值）；没有这个参数、或页面不能改的返回空
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>值</returns>
        Task<string> GetEditableParam(string key);

        /// <summary>
        /// 获取系统日志数
        /// </summary>
        /// <param name="operator">操作者</param>
        /// <param name="ipAddress">操作地址</param>
        /// <param name="message">操作信息</param>
        /// <param name="start">最早</param>
        /// <param name="end">最晚</param>
        /// <returns>日志数</returns>
        Task<int> GetLogCount(string @operator, string ipAddress, string message, DateTime? start, DateTime? end);

        /// <summary>
        /// 获取系统日志列表
        /// </summary>
        /// <param name="operator">操作者</param>
        /// <param name="ipAddress">操作地址</param>
        /// <param name="message">操作信息</param>
        /// <param name="start">最早</param>
        /// <param name="end">最晚</param>
        /// <param name="offset">偏移</param>
        /// <param name="limit">限制</param>
        /// <returns>结果视图</returns>
        Task<IEnumerable<Log>> GetLogList(string @operator, string ipAddress, string message, DateTime? start, DateTime? end, int? offset, int? limit);
    }
}
