using AutoMapper;
using Kean.Domain.Interface.Commands;
using Kean.Domain.Interface.Enums;
using Kean.Domain.Interface.Events;
using Kean.Domain.Interface.Models;
using Kean.Domain.Interface.Repositories;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.CommandHandlers
{
    /// <summary>
    /// 异步输入命令处理程序
    /// </summary>
    public sealed class AsyncInputCommandHandler(
        IMapper mapper,                             // 模型映射
        ICommandBus commandBus,                     // 命令总线
        INotification notification,                 // 总线通知
        IInterfaceRepository interfaceRepository    // 接口仓库
    ) : CommandHandler<AsyncInputCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(AsyncInputCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                switch (command.State)
                {
                    case AsyncState.Initializing:
                        command.Executed ??= 0;
                        await interfaceRepository.CreateInput(mapper.Map<Protocol>(command));
                        break;

                    case AsyncState.Loading:
                        Output(nameof(command.Queue), (await interfaceRepository.GetInputs(command.Scope, command.Function))
                            .Where(i => DateTime.Now.Subtract(i.Timestamp).TotalSeconds >= i.Executed * (i.Executed + 1) / 2) // 随着尝试次数增加，逐渐延迟处理：0s,1s,3s,6s,10s...
                            .ToArray());
                        break;

                    case AsyncState.Executing:
                        //subtract subtract subtract subtract subtract subtract 
                        if (command.Timeout > 0 && DateTime.Now.Subtract(command.Timestamp).TotalMilliseconds > command.Timeout)
                        {
                            command.Result = null;
                            await interfaceRepository.RemoveInput(command.Id.Value);
                        }
                        else
                        {
                            await commandBus.Trigger(mapper.Map<AsyncInputExecutingEvent>(command), cancellationToken);
                            var failure = notification.FirstOrDefault();
                            if (failure == null)
                            {
                                command.Result = true;
                                await interfaceRepository.RemoveInput(command.Id.Value);
                            }
                            else
                            {
                                command.Result = false;
                                command.Remark = failure.ErrorMessage;
                            }
                        }
                        break;

                    case AsyncState.Executed:
                        if (command.Result.HasValue)
                        {
                            if (!command.Result.Value)
                            {
                                await interfaceRepository.UpdateInput(command.Id.Value, command.Executed.Value + 1);
                            }
                            await commandBus.Trigger(mapper.Map<AsyncInputExecutedEvent>(command), cancellationToken);
                        }
                        break;
                }
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
