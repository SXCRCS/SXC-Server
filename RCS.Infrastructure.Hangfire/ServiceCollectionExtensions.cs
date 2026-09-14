using Hangfire;
using Hangfire.Redis.StackExchange;
using Hangfire.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;

namespace Kean.Infrastructure.Hangfire
{
    /// <summary>
    /// ServiceCollection 扩展方法
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// 向服务描述中追加 Hangfire 配置
        /// </summary>
        /// <param name="services">服务描述符</param>
        /// <param name="setupAction">配置项</param>
        /// <returns>服务描述符</returns>
        public static IServiceCollection AddHangfire(this IServiceCollection services, Action<HangfireOptions> setupAction)
        {
            var options = new HangfireOptions();
            setupAction.Invoke(options);
            return services
                .AddHangfire((serviceProvider, globalConfiguration) =>
                {
                    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
                    HangfireConfiguration.Load(configuration);
                    globalConfiguration.SetDataCompatibilityLevel(CompatibilityLevel.Version_170)
                        .UseSimpleAssemblyNameTypeSerializer()
                        .UseRecommendedSerializerSettings()
                        .UseRedisStorage(HangfireConfiguration.Get("RedisStorage:ConnectionString"), new()
                        {
                            Db = int.Parse(HangfireConfiguration.Get("RedisStorage:Database")),
                            SucceededListSize = 999,
                            DeletedListSize = 999,
                            InvisibilityTimeout = TimeSpan.FromMinutes(30) // 任务处理的最大时间 Kevin  
                        })
                        .UseFilter(new AutomaticRetryAttribute { Attempts = 0 })
                        .UseFilter(new ExpirationTimeoutAttribute { TimeSpan = TimeSpan.FromMinutes(1) });
                })
                .AddHangfireServer(options =>
                {
                    options.SchedulePollingInterval = TimeSpan.FromSeconds(1);
                    #if DEBUG
                    options.WorkerCount = 1;
                    #endif
                })
                .AddHostedService(serviceProvider =>
                {
                    #if DEBUG
                    foreach (var item in JobStorage.Current.GetConnection().GetRecurringJobs())
                    {
                        RecurringJob.RemoveIfExists(item.Id);
                    }
                    #endif
                    return new HostedService(options.RecurringJobs);
                });
        }
    }
}
