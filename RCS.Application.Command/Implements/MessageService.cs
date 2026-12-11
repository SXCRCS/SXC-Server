using AutoMapper;
using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Message.Commands;
using System;
using System.Collections.Generic;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// 消息服务
    /// </summary>
    public sealed class MessageService(
        IMapper mapper,             // 模型映射
        ICommandBus commandBus,     // 命令总线
        INotification notification  // 总线通知
    ) : IMessageService
    {
        /*
         * 实现 Kean.Application.Command.Interfaces.IMessageService.Connect 方法
         */
        public async System.Threading.Tasks.Task Connect(string token, string id, Func<IEnumerable<string>, System.Threading.Tasks.Task> notifyHandler)
        {
            var command = new ConnectCommand
            {
                Token = token,
                Id = id
            };
            await commandBus.Execute(command);
            command.Connection.NotifyHandler ??= notifyHandler;   // 异步委托直接挂上，不再 .Wait() 同步阻塞
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IMessageService.Disconnect 方法
         */
        public async System.Threading.Tasks.Task Disconnect(string token, string id)
        {
            await commandBus.Execute(new DisconnectCommand
            {
                Token = token,
                Id = id
            });
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IMessageService.SendMessage 方法
         */
        public async System.Threading.Tasks.Task<bool> SendMessage(Message message, params int[] targets)
        {
            var command = mapper.Map<SendMessageCommand>(message);
            command.Targets = targets;
            await commandBus.Execute(command);
            return notification.Count == 0;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IMessageService.MarkMessage 方法
         */
        public async System.Threading.Tasks.Task<IEnumerable<int>> MarkMessage(int userId, IEnumerable<int> messageId, bool flag)
        {
            var command = new MarkMessageCommand
            {
                UserId = userId,
                MessageId = messageId,
                Flag = flag
            };
            await commandBus.Execute(command);
            return command.MessageId;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IMessageService.DeleteMessage 方法
         */
        public async System.Threading.Tasks.Task<IEnumerable<int>> DeleteMessage(int userId, IEnumerable<int> messageId)
        {
            var command = new DeleteMessageCommand
            {
                UserId = userId,
                MessageId = messageId
            };
            await commandBus.Execute(command);
            return command.MessageId;
        }
    }
}
