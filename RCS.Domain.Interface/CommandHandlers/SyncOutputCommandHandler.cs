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
    /// 同步输出命令处理程序
    /// </summary>
    public sealed class SyncOutputCommandHandler(
        IMapper mapper,             // 模型映射
        ICommandBus commandBus,     // 命令总线
        INotification notification  // 总线通知
    ) : CommandHandler<SyncOutputCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SyncOutputCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                //IsValid  校验器是bool  触发
                var @event0 = mapper.Map<SyncOutputExecutingEvent>(command);
                if (@event0.Data != null &&
                    @event0.Data is not string &&
                    @event0.Data is not DateTime &&
                    @event0.Data.GetType().IsPrimitive == false)
                {
                    @event0.Data = JToken.FromObject(@event0.Data);
                }
                @event0.Respond = response => Output(nameof(command.Response), response);//我给你翻译一下 command.Response = response; 老咕噜棒子
                await commandBus.Trigger(@event0, cancellationToken);
                var @event1 = mapper.Map<SyncOutputExecutedEvent>(command);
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
