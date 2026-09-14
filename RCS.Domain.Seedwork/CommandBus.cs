using FluentValidation.Results;
using MediatR;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 命令总线
    /// </summary>
    public sealed class CommandBus(IMediator mediator, IUnitOfWork unitOfWork, INotification notification, ILogger<CommandBus> logger) : ICommandBus
    {
        /*
         * 实现接口 Kean.Domain.ICommandBus.Execute ，表示执行命令
         * 基于 MediatR 请求方式
         */
        public async Task Execute(ICommand command, CancellationToken cancellationToken = default)
        {
            var hash = default(string);
            var stopwatch = default(Stopwatch);
            var exception = default(Exception);
            var log = command.Log();
            if (unitOfWork.IsEntered)
            {
                // 一般在其他 Command 的 Handler 或相关 EventHandler 中执行命令，会到这里
                if (log != null)
                {
                    hash = $"{unitOfWork.Number}-{Math.Abs(command.GetHashCode())}";
                    logger.LogDebug(log.EventId, $"过程【{{Hash}}】开始：{log.Message}", [hash, .. log.Args]);
                    stopwatch = Stopwatch.StartNew();
                }
                await mediator.Send(command, cancellationToken)
                    .ContinueWith(task => exception = task.Exception, cancellationToken);
            }
            else
            {
                // 一般首次执行 Command 会到这里，创建工作单元，同时开启事务
                using (unitOfWork.Enter())
                {
                    if (log != null)
                    {
                        hash = $"{unitOfWork.Number}-{Math.Abs(command.GetHashCode())}";
                        logger.LogDebug(log.EventId, $"过程【{{Hash}}】开始：{log.Message}", [hash, .. log.Args]);
                        stopwatch = Stopwatch.StartNew();
                    }
                    //测试用
                    var stackTrace = new StackTrace();
                    var stackFrames = stackTrace.GetFrames();
                    await mediator.Send(command, cancellationToken).ContinueWith(task =>
                    {
                        if ((exception = task.Exception) == null)
                        {
                            // 如果没有异常通知则提交事务，否则回滚（Dispose时会回滚）
                            if (notification.Count == 0)
                            {
                                //unitOfWork.Exit();
                                try
                                {
                                    unitOfWork.Exit();
                                }
                                catch (Exception ex)
                                {

                                    var cmd = command;
                                    var frame = stackFrames;
                                }
                            }
                        }
                        else
                        {
                            unitOfWork.Catch(exception.InnerException);
                        }
                    }, cancellationToken);
                }
                // 重试
                if (unitOfWork.IsDeadlock)
                {
                    await Task.Delay(Random.Shared.Next(10, 100), cancellationToken);
                    exception = null;
                    notification.Clear();
                    //logger.LogDebug(log.EventId, "过程【{Hash}】重试：{Reason}。", hash, "死锁");
                    //Update KUn 108.0: log 可能为 null（如 Hangfire 命令未实现 Log / Queue 未就绪），重试日志需判空，避免 NRE 打断死锁重试
                    //logger.LogDebug(log.EventId, "过程【{Hash}】重试：{Reason}。", hash, "死锁");
                    if (log != null)
                    {
                        logger.LogDebug(log.EventId, "过程【{Hash}】重试：{Reason}。", hash, "死锁");
                    }
                    else
                    {
                        logger.LogDebug("过程【{Hash}】重试：{Reason}。", hash, "死锁");
                    }


                    using (unitOfWork.Enter())
                    {
                        await mediator.Send(command, cancellationToken).ContinueWith(task =>
                        {
                            if ((exception = task.Exception) == null && notification.Count == 0)
                            {
                                unitOfWork.Exit();
                            }
                        }, cancellationToken);
                    }
                }
            }
            if (log != null)
            {
                for (var i = 0; i < notification.Count; i++)
                {
                    logger.LogDebug(log.EventId, $"过程【{{Hash}}】中断：#{i + 1} {{Failure}}。", hash, $"{notification[i].ErrorMessage}（{notification[i].PropertyName}：{notification[i].AttemptedValue}）");
                }
                if (exception != null)
                {
                    while (exception is AggregateException ae && ae.InnerException != null)
                    {
                        exception = ae.InnerException;
                    }
                    logger.LogDebug(log.EventId, $"过程【{{Hash}}】中断：#{notification.Count + 1} {{Failure}}。", hash, $"捕获异常：{exception.Message}");
                }
                logger.LogDebug(log.EventId, "过程【{Hash}】结束：耗时{TimeSpan}ms。", hash, stopwatch.ElapsedMilliseconds);
            }
            if (exception != null)
            {
                while (exception is AggregateException ae)
                {
                    exception = ae.InnerException;
                }

                throw new Exception($"{hash}", exception);
            }
        }

        /*
         * 实现接口 Kean.Domain.ICommandBus.Trigger ，表示触发事件
         * 基于 MediatR 广播方式
         */
        public async Task Trigger(IEvent @event, CancellationToken cancellationToken = default)
        {
            await mediator.Publish(@event, cancellationToken);
        }

        /*
         * 实现接口 Kean.Domain.ICommandBus.Notify ，表示发送通知
         * 主要用于 Command 和 Event 的异常信息缓存
         * 基于 MediatR 广播方式
         */
        public async Task Notify(string errorMessage, string propertyName = default, object attemptedValue = default, object errorCode = default, CancellationToken cancellationToken = default)
        {
            //mediator 中介者实例
            await mediator.Publish(new NotificationEvent(errorCode, propertyName, errorMessage, attemptedValue), cancellationToken);
        }

        /*
         * 实现接口 Kean.Domain.ICommandBus.Notify ，表示发送通知
         * 针对 Command 中 ValidationResult 的缓存
         * 基于 MediatR 广播方式
         */
        public async Task Notify(ValidationResult validationResult, CancellationToken cancellationToken = default)
        {
            foreach (var item in validationResult.Errors)
            {
                await mediator.Publish(new NotificationEvent(item.ErrorCode, item.ErrorMessage, item.PropertyName, item.AttemptedValue), cancellationToken);
            }
        }

    }
}
