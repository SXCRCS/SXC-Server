using AutoMapper;
using Kean.Domain.Interface.Commands;
using Kean.Domain.Interface.Events;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Interface.CommandHandlers
{
    /// <summary>
    /// 同步输入命令处理程序
    /// </summary>
    public sealed class SyncInputCommandHandler(
        IMapper mapper,             // 模型映射
        ICommandBus commandBus,     // 命令总线
        INotification notification  // 总线通知
    ) : CommandHandler<SyncInputCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncInputCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var @event0 = mapper.Map<SyncInputExecutingEvent>(command);
                if (@event0.Data != null &&
                    @event0.Data is not string &&
                    @event0.Data is not DateTime &&
                    @event0.Data.GetType().IsPrimitive == false)
                {
                    @event0.Data = JToken.FromObject(@event0.Data);
                }
                @event0.Respond = response => Output(nameof(command.Response), response);
                await commandBus.Trigger(@event0, cancellationToken);
                var @event1 = mapper.Map<SyncInputExecutedEvent>(command);
                @event1.Data = event0.Data;
                var failure = notification.FirstOrDefault();
                if (failure == null)
                {
                    @event1.Result = true;
                }
                else
                {
                    @event1.Result = false;
                    @event1.Remark = failure.ErrorMessage;
                }
                await commandBus.Trigger(@event1, cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
