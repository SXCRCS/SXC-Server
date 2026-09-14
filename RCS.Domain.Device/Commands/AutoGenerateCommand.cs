using Newtonsoft.Json.Linq;
using System.Collections.Generic;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 生成指令命令
    /// </summary>
    public class AutoGenerateCommand : ICommand
    {
        /// <summary>
        /// 任务队列
        /// </summary>
        private Queue<JObject> Queue { get; set; }

        /// <summary>
        /// 命令参数
        /// </summary>
        [Output]
        public JObject Parameter { get; private set; }

        /// <summary>
        /// 下一条命令
        /// </summary>
        [Output]
        public AutoGenerateCommand Next { get; private set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Queue == null ? null : new(DomainParameter.LogEventId, "针对任务 #{Task} 生成指令。", Parameter.Value<int>("Id"));
    }
}
