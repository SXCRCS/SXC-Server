using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 完成指令组命令
    /// </summary>
    public class AutoCompleteCommand : ICommand
    {
        /// <summary>
        /// 指令组队列
        /// 
        /// </summary>
        private Queue<IGrouping<int, Instruction>> Queue { get; set; }

        /// <summary>
        /// 命令参数
        /// </summary>
        [Output]
        public JObject Parameter { get; private set; }

        /// <summary>
        /// 下一条命令
        /// </summary>
        [Output]
        public AutoCompleteCommand Next { get; private set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Queue == null ? null : new(DomainParameter.LogEventId, "完成指令组（任务）#{Task}。", Parameter.Value<int>("Task"));
    }
}

