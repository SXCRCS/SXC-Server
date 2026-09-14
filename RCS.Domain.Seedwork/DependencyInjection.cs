using Microsoft.Extensions.DependencyInjection;
using System.Reflection;

namespace Kean.Domain.Seedwork
{
    /// <summary>
    /// 依赖注入
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Domain.Seedwork.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            var assembly = Assembly.GetExecutingAssembly();
            services.AddMediatR(configuration => configuration.RegisterServicesFromAssembly(assembly)); // 注册 MediatR
            services.AddHostedService<EventBus>().AddSingleton(EventBus.Factory); // 事件总线
            services.AddScoped<ICommandBus, CommandBus>(); // 命令总线
            services.AddScoped<INotification, Notification>(); // 总线通知
        }
    }
}
