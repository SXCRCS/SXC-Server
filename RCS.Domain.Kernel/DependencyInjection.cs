using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Kean.Domain.Kernel.Legacy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kean.Domain.Kernel
{
    /// <summary>
    /// 依赖注入
    /// 照 Domain.Device 的写法：AddDomain 注册本程序集的命令 / 事件处理器（MediatR），再注册内核单例
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Domain.Kernel.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            services.AddDomain();

            // 内核实例持有者（单例）：KernelBackground 构造内核后挂载，命令处理器经它取实例；未挂载 = 内核未启动
            services.AddSingleton<KernelHost>();

            // 宿主层配置默认值；改为 TryAdd：Startup 先按 appsettings 的 Kernel 节注册绑定好的实例，这里只在没注册时兜底（默认 Mode=Off，主程序行为不变）
            services.TryAddSingleton(new KernelOptions());
            services.AddScoped<TaskFlow.IManualFlowSnapshot, TaskFlow.ManualFlowSnapshot>();
            services.AddScoped<Simulation.IWmsSimulationSnapshot, Simulation.WmsSimulationSnapshot>();

            // 车辆实时上行反馈（进程级单例，经 Domain.Shared 供连接层无锁直投各车邮箱）
            services.AddSingleton<Shared.IKernelVehicleFeed, Services.KernelVehicleFeed>();

            // 旧人工入口转调内核（旧处理器经 Domain.Shared 接口调用；Active 才转调）；命令总线是 Scoped，所以按 Scoped 注册
            services.AddScoped<Shared.IKernelManualPort, Legacy.KernelManualPort>();

            // 场地地图服务：构造注入 Repositories.ISiteMapRepository，随命令作用域（Scoped）
            services.AddScoped<Runtime.ISiteMapService, Services.SiteMapService>();

            // 会话级存储（Scoped）：每次启动内核开一个作用域，三个存储同生命周期、共用写权令牌，随会话释放
            services.AddScoped<Services.PersistentKernelStore>();
            services.AddScoped<Services.PersistentDeviceTaskStore>();
            services.AddScoped<Services.PersistentJobStore>();
            services.AddScoped<Services.KernelSessionStores>();

            // 策略工厂（可通过 DI 覆盖派车 / 充电策略）与会话装配 / 旧字典配置适配
            services.TryAddSingleton<Strategies.IKernelPolicyFactory, Strategies.DefaultKernelPolicyFactory>();
            services.AddScoped<Legacy.ILegacyDictConfigAdapter, Legacy.LegacyDictConfigAdapter>();
            services.AddScoped<Services.IKernelSessionFactory, Services.KernelSessionFactory>();

            // 无会话状态的端口实现（Singleton）：仓储是 Scoped，经构造注入的 IBackgroundWorkUnit<仓储> 每次调用开一个短作用域和事务
            services.AddSingleton<Runtime.IBusinessTaskPort, Services.BusinessTaskService>();
            services.AddSingleton<Runtime.IKernelProjectionSink, Services.PersistentProjectionSink>();
            services.AddSingleton<Runtime.IKernelAuditSink, Services.PersistentKernelAuditSink>();
            services.AddSingleton<Runtime.IKernelUserOpLog, Services.PersistentUserOpLog>();
        }
    }
}
