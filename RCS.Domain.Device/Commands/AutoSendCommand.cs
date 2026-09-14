using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 发送指令命令
    /// </summary>
    public class AutoSendCommand : ICommand
    {
        /// <summary>
        /// 指令队列
        /// </summary>
        private Queue<Instruction> Queue { get; set; }

        /// <summary>
        /// 命令参数
        /// </summary>
        [Output]
        public JObject Parameter { get; private set; }

        /// <summary>
        /// 下一条命令
        /// </summary>
        [Output]
        public AutoSendCommand Next { get; private set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Queue == null ? null : new(DomainParameter.LogEventId, "向电气发送指令 #{Id}。", Parameter.Value<int>("Id"));
    }
}
