using Kean.Domain.Message.Commands;
using Kean.Domain.Shared;
using System.Threading.Tasks;

namespace Kean.Domain.Message
{
    /// <summary>
    /// 共享服务
    /// </summary>
    public class SharedService(
        ICommandBus commandBus  // 命令总线
    ) : IMessageService
    {
        /*
         * 实现 Kean.Domain.Shared.IMessageService.SendMessage 方法
         */
        public Task SendMessage(string subject, string content, int source, params int[] targets) =>
            commandBus.Execute(new SendMessageCommand
            {
                Subject = subject,
                Content = content,
                Source = source,
                Targets = targets
            });
    }
}
