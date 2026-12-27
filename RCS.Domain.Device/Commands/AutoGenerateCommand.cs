using Newtonsoft.Json.Linq;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 生成指令命令
    /// </summary>
    public class AutoGenerateCommand : ICommand
    {
        /// <summary>
        /// 要拆的这张控制单；空 = 第一条命令，只取清单。跟着命令走，死锁重做时还是同一张
        /// </summary>
        public JObject Parameter { get; internal set; }

        /// <summary>
        /// 下一条命令：取清单时就全部排好，这一张出错也能接着做下一张
        /// </summary>
        [Output]
        public AutoGenerateCommand Next { get; internal set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Parameter == null ? null : new(DomainParameter.LogEventId, "针对任务 #{Task} 生成指令。", Parameter.Value<int>("Id"));
    }
}
