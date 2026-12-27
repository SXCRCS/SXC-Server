using Kean.Domain.Device.Models;
using System.Linq;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 完成指令组命令
    /// </summary>
    public class AutoCompleteCommand : ICommand
    {
        /// <summary>
        /// 要完成的这一组指令；空 = 第一条命令，只取清单。跟着命令走，死锁重做时还是同一张
        /// </summary>
        public IGrouping<int, Instruction> Parameter { get; internal set; }

        /// <summary>
        /// 下一条命令：取清单时就全部排好，这一张出错也能接着做下一张
        /// </summary>
        [Output]
        public AutoCompleteCommand Next { get; internal set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Parameter == null ? null : new(DomainParameter.LogEventId, "完成指令组（任务）#{Task}。", Parameter.Key);
    }
}

