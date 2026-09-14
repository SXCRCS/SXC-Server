using Newtonsoft.Json.Linq;
using System.Collections.Generic;
using static Mysqlx.Expect.Open.Types.Condition.Types;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 生成指令命令
    /// </summary>
    public class AutoGenerateFourCommand : ICommand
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
        public AutoGenerateFourCommand Next { get; private set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Queue == null ? null : new(DomainParameter.LogEventId, "针对任务 #{Task} 生成指令。", Parameter.Value<int>("Id"));





        public struct CreateMessage
        {
            public int TaskNo;        //大任务号
            public string PalletBarcode;       //托盘条码
            public int TaskKind;   //任务类型
            public KeyValuePair<string, string> Original;         //大任务起点   货位 号 和设备号
            public KeyValuePair<string, string> Destination;     
            public int relControlID;        //关联任务号
            public string startGroup;        //起始货位组
            public int priority;        //优先级
          
        };




    }
}
