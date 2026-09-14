using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 四向车 小任务处理
    /// </summary>
    public class AutoFinishRmsinstructionsCommand : ICommand
    {
        /// <summary>
        /// 指令组队列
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

        public string OneLayerChukuCellCode = "01-01-20";
        public string TwoLayerChukuCellCode = "02-01-20";
        public string ThreeLayerChukuCellCode = "03-01-20";
        public string FourLayerChukuCellCode = "04-01-20";




    }

}

