using Kean.Application.Command.ViewModels;
using System.Threading.Tasks;

namespace Kean.Application.Command.Interfaces
{
    /// <summary>
    /// 表示接口命令服务
    /// </summary>
    public interface IInterfaceService
    {
        /// <summary>
        /// 接口输入
        /// </summary>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能码</param>
        /// <param name="unique">唯一标识</param>
        /// <param name="message">报文</param>
        /// <param name="data">关键数据</param>
        /// <param name="async">是否异步</param>
        /// <param name="timeout">异步超时时间（毫秒）</param>
        /// <returns>应答及失败信息</returns>
        Task<(object Response, Failure Failure)> Input(string scope, string function, string unique, string message, object data, bool async, int? timeout = null);

        /// <summary>
        /// 接口输出
        /// </summary>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能码</param>
        /// <param name="unique">唯一标识</param>
        /// <param name="message">报文</param>
        /// <param name="data">关键数据</param>
        /// <param name="async">是否异步</param>
        /// <param name="timeout">异步超时时间（毫秒）</param>
        /// <returns>应答及失败信息</returns>
        Task<(object Response, Failure Failure)> Output(string scope, string function, string unique, string message, object data, bool async, int? timeout = null);

        /// <summary>
        /// 处理异步输入
        /// </summary>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能码</param>
        System.Threading.Tasks.Task AsyncInputs(string scope = null, string function = null);

        /// <summary>
        /// 处理异步输出
        /// </summary>
        /// <param name="scope">作用域</param>
        /// <param name="function">功能码</param>
        System.Threading.Tasks.Task AsyncOutputs(string scope = null, string function = null);
    }
}
