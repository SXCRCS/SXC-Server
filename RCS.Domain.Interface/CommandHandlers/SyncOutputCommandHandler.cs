using AutoMapper;
using Kean.Domain.Interface.Commands;
using Kean.Domain.Interface.Events;
using Newtonsoft.Json.Linq;
using System;
using System.Linq;
using System.Runtime.ExceptionServices;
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
                @event0.Respond = response => Output(nameof(command.Response), response);//我给你翻译一下 command.Response = response; 
                Exception error = null;
                try
                {
                    await commandBus.Trigger(@event0, cancellationToken);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                // 不管成没成都记接口日志；出错的记完照样往上抛，由命令总线整笔撤销（死锁的重做）
                var @event1 = mapper.Map<SyncOutputExecutedEvent>(command);
                @event1.Data = event0.Data;
                @event1.Remark = error?.GetBaseException().Message ?? notification.FirstOrDefault()?.ErrorMessage;
                @event1.Result = error == null && notification.Count == 0;
                await commandBus.Trigger(@event1, cancellationToken);
                if (error != null)
                {
                    ExceptionDispatchInfo.Throw(error);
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
