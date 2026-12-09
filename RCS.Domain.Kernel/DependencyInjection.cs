using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kean.Domain.Kernel
{
    /// <summary>
    /// 依赖注入
    /// shk：照 Domain.Device 的写法：AddDomain 注册本程序集的命令 / 事件处理器（MediatR），再注册内核单例【迁移方案§2.3.3】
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

            // shk：内核实例持有者（单例）：KernelBackground 构造内核后挂载，命令处理器经它取实例；未挂载 = 内核未启动
            services.AddSingleton<KernelHost>();

            // shk：宿主层配置默认值；E-1 改为 TryAdd：Startup 先按 appsettings 的 Kernel 节注册绑定好的实例，这里只在没注册时兜底（默认 Mode=Off，主程序行为不变）【迁移方案§2.3.12 E-1】
            services.TryAddSingleton(new KernelOptions());

            // shk：旧调度作业门控（宿主作业经 Domain.Shared 接口调用；只有 Active 挂载时跳过）【迁移方案§2.3.12 E-3】
            services.AddSingleton<Shared.ILegacyJobGate, LegacyJobGate>();

            // shk：旧人工入口转调内核（旧处理器经 Domain.Shared 接口调用；Active 才转调）；命令总线是 Scoped，所以按 Scoped 注册【迁移方案§2.3.12 E-4】
            services.AddScoped<Shared.IKernelManualPort, KernelManualPort>();

            // 纯领域持久化服务端口（调用 Infrastructure.Repository 提供的 Scoped IXxxRepository）
            // shk：事务统一走 Seedwork 的 IBackgroundWorkUnit（Seedwork 注册）→ CommandBus 提交，内核不再自行 Enter / Exit【内核集成开发规格§3】
            services.AddSingleton<ISiteMapService, SiteMapService>();
            services.AddSingleton<IKernelStore, PersistentKernelStore>();
            services.AddSingleton<IDeviceTaskStore, PersistentDeviceTaskStore>();
            services.AddSingleton<PersistentJobStore>();
            services.AddSingleton<IPersistentJobStore>(sp => sp.GetRequiredService<PersistentJobStore>());
            services.AddSingleton<IJobStore>(sp => sp.GetRequiredService<PersistentJobStore>());
            services.AddSingleton<IBusinessTaskPort, BusinessTaskService>();
            services.AddSingleton<IKernelProjectionSink, PersistentProjectionSink>();
            services.AddSingleton<IKernelAuditSink, PersistentKernelAuditSink>();
            services.AddSingleton<IKernelUserOpLog, PersistentUserOpLog>();
        }
    }
}
