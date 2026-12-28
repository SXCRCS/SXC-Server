using Kean.Domain.Device.Models;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 发送指令命令
    /// </summary>
    public class AutoSendCommand : ICommand
    {
        /// <summary>
        /// 要发送的这条指令；空 = 第一条命令，只取清单。跟着命令走，死锁重做时还是同一张
        /// </summary>
        public Instruction Parameter { get; internal set; }

        /// <summary>
        /// 下一条命令：取清单时就全部排好，这一张出错也能接着做下一张
        /// </summary>
        [Output]
        public AutoSendCommand Next { get; internal set; }

        /// <summary>
        /// 已经写给下位机。这以后才出错的，库里撤销了，下位机上的撤不回来
        /// </summary>
        [Output]
        public bool Written { get; internal set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Parameter == null ? null : new(DomainParameter.LogEventId, "向电气发送指令 #{Id}。", Parameter.Id);
    }
}
