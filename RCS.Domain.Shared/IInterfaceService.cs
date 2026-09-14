using System.Threading.Tasks;

namespace Kean.Domain.Shared
{
    /// <summary>
    /// 表示接口域共享服务
    /// </summary>
    public interface IInterfaceService
    {
        /// <summary>
        /// 异步输出
        /// </summary>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能码</param>
        /// <param name="unique">唯一标识</param>
        /// <param name="message">原始报文</param>
        /// <param name="data">数据</param>
        /// <param name="timeout">超时时间（毫秒）</param>
        Task AsyncOutput(string scope, string function, string unique, string message, object data, int? timeout = null);

        /// <summary>
        /// 同步输出
        /// </summary>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能码</param>
        /// <param name="unique">唯一标识</param>
        /// <param name="message">原始报文</param>
        /// <param name="data">数据</param>
        /// <returns>应答</returns>
        Task<object> SyncOutput(string scope, string function, string unique, string message, object data);
    }
}
