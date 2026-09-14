using Kean.Domain.Interface.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.Repositories
{
    /// <summary>
    /// 表示接口仓库
    /// </summary>
    public interface IInterfaceRepository
    {
        /// <summary>
        /// 获取异步输入队列
        /// </summary>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能码</param>
        Task<IEnumerable<Protocol>> GetInputs(string scope, string function);

        /// <summary>
        /// 创建异步输入
        /// </summary>
        /// <param name="protocol">协议</param>
        /// <returns>创建成功返回 ID</returns>
        Task<int> CreateInput(Protocol protocol);

        /// <summary>
        /// 更新异步输入
        /// </summary>
        /// <param name="id">标识</param>
        /// <param name="count">计数</param>
        Task UpdateInput(int id, int count);

        /// <summary>
        /// 移除异步输入
        /// </summary>
        /// <param name="id">标识</param>
        Task RemoveInput(int id);

        /// <summary>
        /// 获取异步输出队列
        /// </summary>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能码</param>
        Task<IEnumerable<Protocol>> GetOutputs(string scope, string function);

        /// <summary>
        /// 创建异步输出
        /// </summary>
        /// <param name="protocol">协议</param>
        /// <returns>创建成功返回 ID</returns>
        Task<int> CreateOutput(Protocol protocol);

        /// <summary>
        /// 更新异步输出
        /// </summary>
        /// <param name="id">标识</param>
        /// <param name="count">计数</param>
        Task UpdateOutput(int id, int count);

        /// <summary>
        /// 移除异步输出
        /// </summary>
        /// <param name="id">标识</param>
        Task RemoveOutput(int id);

        /// <summary>
        /// 记录日志
        /// </summary>
        /// <param name="protocol">协议</param>
        Task WriteLog(Protocol protocol);
    }
}
