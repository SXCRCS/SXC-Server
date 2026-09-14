using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System.Collections;
using System.Collections.Generic;

namespace Kean.Domain.Device.Commands
{

    public class UpdateRMSTaskClueCommand : ICommand
    {


        /// <summary>
        /// 每次执行提示信息成功时候输入日志
        /// </summary>
        public string clueLog { get; set; }

        /// <summary>
        /// 当前的提示信息
        /// </summary>
        public string clue { get; set; }

        /// <summary>
        /// 当前错误编码
        /// </summary>
        public int? ErrorSplitStatus { get; set; }

        /// <summary>
        /// 当前正在执行的RMSTask
        /// </summary>
        public RMSTasks task { get; set; }
        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            clueLog == null ? null : new(DomainParameter.LogEventId, "开始更新RMSTASK提示信息#{clueLog}。", clueLog);

    }
}
