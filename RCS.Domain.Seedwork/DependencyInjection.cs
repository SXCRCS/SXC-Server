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
            services.AddScoped<IWorkUnit, WorkUnit>(); // shk：工作单元执行入口（当前作用域）【内核集成开发规格§3】
            services.AddSingleton<IBackgroundWorkUnit, BackgroundWorkUnit>(); // shk：后台工作单元入口（每次新建短作用域）【内核集成开发规格§3】
            services.AddScoped(typeof(IWorkUnit<>), typeof(WorkUnit<>)); // 带仓储的工作单元（仓储构造注入）
            services.AddScoped(typeof(IWorkUnit<,>), typeof(WorkUnit<,>));
            services.AddSingleton(typeof(IBackgroundWorkUnit<>), typeof(BackgroundWorkUnit<>)); // 带仓储的后台工作单元
            services.AddSingleton(typeof(IBackgroundWorkUnit<,>), typeof(BackgroundWorkUnit<,>));
            services.AddSingleton(typeof(IScopeFactory<>), typeof(ScopeFactory<>)); // 作用域工厂
        }
    }
}
