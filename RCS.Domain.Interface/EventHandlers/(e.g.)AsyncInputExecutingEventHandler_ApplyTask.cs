/*
 * 这是一个例子，表示对外部调用 WMS 创建任务接口的处理
 */

using AutoMapper;
using Kean.Domain.Interface.Commands;
using Kean.Domain.Interface.Events;
using MediatR;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using static System.Formats.Asn1.AsnWriter;

namespace Kean.Domain.Interface.EventHandlers
{
    /// <summary>
    /// Update KUn 3.0 相当于一个模板例子
    /// 异步触发apply   对应不同scop 分发不同的outPut调用安迈取出接口的数据
    /// </summary>
    public class AsyncInputExecutingEventHandler_ApplyTask : EventHandler<AsyncInputExecutingEvent>
    {
        private readonly IMapper _mapper;
        private readonly IEventBus _eventBus;
        private readonly ICommandBus _commandBus;
        private readonly INotification _notification;

        // 根据实际情况依赖注入
        
        public AsyncInputExecutingEventHandler_ApplyTask
            (
            IMapper mapper,
            IEventBus eventBus,
            ICommandBus commandBus,     // 命令总线
            INotification notification  // 总线通知
         )
        {
            _mapper = mapper;
            _eventBus = eventBus;
            _commandBus = commandBus;
            _notification = notification;
        }

        public override async Task Handle(AsyncInputExecutingEvent @event, CancellationToken cancellationToken)
        {
            if (@event.Scope == "WCS")
            {
                //在这里面调用接口 
                //1.取出对应的数据  取出不同的scope   利用不同的Scope 触发不同的outPut
                //这是都需要同步接口返回数据
                //1.安迈的 3.1 和 3.22
                if (@event.Message is { } && @event.Scope is { })
                {
                    try
                    {
                        var command = new SyncOutputCommand
                        {
                            Scope = @event.Scope,
                            Function = @event.Function,
                            Unique = @event.Unique,
                            Data = @event.Data,
                            Message = @event.Message,
                            Timestamp = DateTime.Now
                        };
                        await _commandBus.Execute(command);

                        if (_notification.FirstOrDefault() is { })
                        {
                            await _commandBus.Notify(nameof(AsyncInputExecutingEvent), ErrorEnum.调用安迈接口返回异常, _notification.FirstOrDefault().ErrorMessage,
                           cancellationToken: cancellationToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        await _commandBus.Notify(nameof(Exception), ErrorEnum.调用安迈接口失败, ex.Message,
                         cancellationToken: cancellationToken);
                    }
                   
                    //return (command.Response, _notification.FirstOrDefault());

                }
            }
        }
    }
}
