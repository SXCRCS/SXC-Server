using MediatR;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Kean.Domain
{
    /// <summary>
    /// 注册 Update KUn  注册addMediatR
    /// Domain 注册扩展
    /// </summary>
    public static class Register
    {
        /// <summary>
        /// 注册当前 Domain
        /// </summary>
        /// <param name="services">服务描述符</param>
        /// <returns>服务描述符</returns>
        public static IServiceCollection AddDomain(this IServiceCollection services)
        {
            var assembly = Assembly.GetCallingAssembly();
            // MediatR 注册当前程序集
            services.AddMediatR(configuration => configuration.RegisterServicesFromAssembly(assembly));
            // 提取事件处理程序
            var notificationHandler = new Stack<ServiceDescriptor>();
            while (true)
            {
                var serviceDescriptor = services.LastOrDefault();
                if (serviceDescriptor == null)
                {
                    break;
                }
                else
                {
                    if (serviceDescriptor.ServiceType.IsAssignableFrom(typeof(INotificationHandler<MediatR.INotification>)))
                    {
                        services.Remove(serviceDescriptor);
                        notificationHandler.Push(serviceDescriptor);
                    }
                    else
                    {
                        break;
                    }
                }
            }
            // 对事件处理程序排序并重新注入
            foreach (var item in notificationHandler.OrderBy(n => n.ImplementationType.GetCustomAttribute<EventHandlerIndexAttribute>()?.Index ?? uint.MaxValue))
            {
                services.AddTransient(item.ServiceType, item.ImplementationType);
            }
            notificationHandler.Clear();
            // 为事件总线注册订阅程序
            foreach (var item in assembly.GetTypes())
            {
                if (item.IsAssignableTo(typeof(ISubscription)))
                {
                    var topic = item.GetCustomAttribute<SubscriptionAttribute>()?.Topic;
                    if (topic != null)
                    {
                        if (EventBus.Subscription.TryGetValue(topic, out var subscription))
                        {
                            (subscription as List<Type>).Add(item);
                        }
                        else
                        {
                            EventBus.Subscription.Add(topic, [item]);
                        }
                        services.AddScoped(item);
                    }
                }
            }
            return services;
        }
    }
}
