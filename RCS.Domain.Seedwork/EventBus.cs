using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 事件总线
    /// </summary>
    public sealed class EventBus(IServiceProvider serviceProvider, ILogger<EventBus> logger) : BackgroundService, IEventBus
    {
        private readonly Channel<(string, object)> _channel = Channel.CreateUnbounded<(string, object)>(); // 事件通道

        /// <summary>
        /// 订阅
        /// </summary>
        internal static IDictionary<string, IEnumerable<Type>> Subscription { get; } =
            new Dictionary<string, IEnumerable<Type>>();

        /// <summary>
        /// 工厂
        /// </summary>
        internal static IEventBus Factory(IServiceProvider serviceProvider) =>
            serviceProvider.GetRequiredService<IEnumerable<IHostedService>>()
            .OfType<IEventBus>()
            .First();

        /*
         * 实现 Kean.Domain.IEventBus.Publish 方法
         */
        public async Task Publish(string topic, object payload, CancellationToken cancellationToken = default)
        {
            await _channel.Writer.WriteAsync((topic, payload), cancellationToken);
        }

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.ExecuteAsync 方法
         */
        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            Task.Factory.StartNew(async () =>
            {
                await foreach (var (topic, payload) in _channel.Reader.ReadAllAsync())
                {
                    if (!Subscription.TryGetValue(topic, out var subscriptions))
                    {
                        continue;
                    }
                    // 一个事件出错（处理、提交、连库）只影响它自己：写了一半的回滚，记日志，接着处理下一个
                    try
                    {
                        // 创建 Scope 独立运行
                        using var scope = serviceProvider.CreateScope();
                        var unitOfWork = scope.ServiceProvider.GetService<IUnitOfWork>();
                        var notification = scope.ServiceProvider.GetService<INotification>();
                        // 创建工作单元，同时开启事务
                        using (unitOfWork.Enter())
                        {
                            // 顺次处理订阅
                            foreach (var subscription in subscriptions)
                            {
                                await (scope.ServiceProvider.GetRequiredService(subscription) as ISubscription).Handle(payload, stoppingToken);
                            }
                            // 如果没有异常通知则提交事务，否则回滚（Dispose时会回滚）
                            if (notification.Count == 0)
                            {
                                unitOfWork.Exit();
                            }
                            else
                            {
                                logger.LogError("事件【{Topic}】处理失败，已回滚：{Failure}", topic, string.Join("；", notification.Select(n => $"{n.ErrorCode} {n.ErrorMessage}（{n.PropertyName}：{n.AttemptedValue}）")));
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "事件【{Topic}】处理失败，已回滚。", topic);
                    }
                }
            }, TaskCreationOptions.LongRunning);
            return Task.CompletedTask;
        }

        /*
         * 实现 Microsoft.Extensions.Hosting.BackgroundService.StopAsync 方法
         */
        public override Task StopAsync(CancellationToken cancellationToken)
        {
            _channel.Writer.Complete();
            return base.StopAsync(cancellationToken);
        }
    }
}
