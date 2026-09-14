using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 四向车 RMS 大任务处理
    /// </summary>
    public class AutoFinishRmsTaskCommand : ICommand
    {
        /// <summary>
        /// 指令组队列
        /// </summary>
        private Queue<IGrouping<int, Instruction>> Queue { get; set; }

        /// <summary>
        /// 四向车任务拆分异常
        /// </summary>
        public int RmsTaskSplitError = 201;
        /// <summary>
        /// 特殊坐标点  左上角集中出库点
        /// </summary>
        //public  string OneLayerHuikuCellCode = "01-01-20;02-01-20;03-01-20;04-01-20";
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
        //CommandLogger ICommand.Log() =>
        //    Queue == null ? null : new(DomainParameter.LogEventId, "拆分（任务）#{Task}。", Parameter.Value<int>("Task"));
    }
}

