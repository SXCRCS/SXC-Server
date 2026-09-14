using Kean.Application.Query.ViewModels;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces
{
    /// <summary>
    /// 表示接口查询服务
    /// </summary>
    public interface IInterfaceService
    {
        /// <summary>
        /// 获取库区数量
        /// </summary>
        /// <param name="type">类型</param>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能</param>
        /// <param name="unique">唯一码</param>
        /// <param name="result">结果</param>
        /// <param name="timeFrom">时间头</param>
        /// <param name="timeTo">时间尾</param>
        /// <returns>结果</returns>
        Task<int> GetInterfaceCount(string type, string scope, string function, string unique, bool? result, DateTime? timeFrom, DateTime? timeTo);

        /// <summary>
        /// 获取库区列表
        /// </summary>
        /// <param name="type">类型</param>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能</param>
        /// <param name="unique">唯一码</param>
        /// <param name="result">结果</param>
        /// <param name="timeFrom">时间头</param>
        /// <param name="timeTo">时间尾</param>
        /// <param name="sort">排序</param>
        /// <param name="offset">偏移</param>
        /// <param name="limit">限制</param>
        /// <returns>结果视图</returns>
        Task<IEnumerable<Interface>> GetInterfaceList(string type, string scope, string function, string unique, bool? result, DateTime? timeFrom, DateTime? timeTo, string sort, int? offset, int? limit);
    }
}
