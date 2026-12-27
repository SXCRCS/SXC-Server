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
                // 和首次执行同一写法：被取消也是没做成，不能当成功
                try
                {
                    await mediator.Send(command, cancellationToken);
                }
                catch (Exception ex)
                {
                    exception = ex;
                }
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
                    // shk：等处理程序真正结束（含取消）再判定提交；作用逻辑：原 ContinueWith 写法在处理程序被取消时 task.Exception 为空会误提交、令牌取消时又会跳过回调，改为 try/await【内核集成开发规格§3】
                    try
                    {
                        await mediator.Send(command, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        exception = ex;
                        unitOfWork.Catch(ex);
                    }
                    // 如果没有异常通知则提交事务，否则回滚（Dispose时会回滚）
                    if (exception == null && notification.Count == 0)
                    {
                        exception = TryExit(command);
                    }
                }
                // 重试
                // shk：工作单元命令只有标明可重放才重试，其余命令保持原行为；作用逻辑：不可重放的工作死锁后直接把异常交给调用方【内核集成开发规格§3】
                if (unitOfWork.IsDeadlock && (command is not WorkUnitCommand workUnit || workUnit.Replayable))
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
                        // shk：重试只做一次，写法同首次；作用逻辑：重试的提交失败同样向调用方传播，不再二次重试【内核集成开发规格§3】
                        try
                        {
                            await mediator.Send(command, cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            exception = ex;
                        }
                        if (exception == null && notification.Count == 0)
                        {
                            exception = TryExit(command);
                        }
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

        /// <summary>
        /// shk：提交工作单元，返回提交异常（成功为 null）；作用逻辑：提交失败不再吞掉，交给 Execute 末尾统一记日志并抛给调用方，
        /// shk：调用方 await 返回即代表事务已真正提交（UnitOfWork.Exit 内同步 Commit），据此保证落库失败不发任务帧；提交失败不走死锁重试，避免重放已部分提交的工作【内核集成开发规格§3】
        /// </summary>
        private Exception TryExit(ICommand command)
        {
            try
            {
                unitOfWork.Exit();
                return null;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "命令【{Command}】提交事务失败。", command.GetType().Name);
                return ex;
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
        public async Task Notify(string propertyName, string errorMessage = default, object attemptedValue = default, object errorCode = default, CancellationToken cancellationToken = default)
        {
            // 形参名与接口 ICommandBus.Notify(propertyName, errorMessage, ...) 对齐（原实现形参名与实参位置同时写反，运行结果正确但易误读；
            // 全库 128 处调用均按"属性名在前、消息在后"传参，行为不变）
            //mediator 中介者实例
            await mediator.Publish(new NotificationEvent(errorCode, errorMessage, propertyName, attemptedValue), cancellationToken);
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
