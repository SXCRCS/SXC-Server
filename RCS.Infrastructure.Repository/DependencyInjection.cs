using Kean.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 依赖注入
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Infrastructure.Repository.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            // 映射
            services.AddAutoMapper(typeof(AutoMapper));

            // 工作单元
            services.AddScoped<IUnitOfWork, UnitOfWork>();

            // 仓库
            services.AddScoped<Domain.App.Repositories.IParamRepository, ParamRepository>();
            services.AddScoped<Domain.App.Repositories.ISecurityRepository, SecurityRepository>();
            services.AddScoped<Domain.App.Repositories.ILogRepository, LogRepository>();
            services.AddScoped<Domain.Identity.Repositories.ISecurityRepository, SecurityRepository>();
            services.AddScoped<Domain.Identity.Repositories.ISessionRepository, SessionRepository>();
            services.AddScoped<Domain.Identity.Repositories.IUserRepository, UserRepository>();
            services.AddScoped<Domain.Message.Repositories.IMessageRepository, MessageRepository>();
            services.AddScoped<Domain.Basic.Repositories.IRoleRepository, RoleRepository>();
            services.AddScoped<Domain.Basic.Repositories.IUserRepository, UserRepository>();
            services.AddScoped<Domain.Interface.Repositories.IInterfaceRepository, InterfaceRepository>();
            services.AddScoped<Domain.Device.Repositories.IDeviceRepository, DeviceRepository>();
            services.AddScoped<Domain.Device.Repositories.IWarehouseRepository, WarehouseRepository>();
            services.AddScoped<Domain.Device.Repositories.IInstructionRepository, InstructionRepository>();
            services.AddScoped<Domain.Device.Repositories.IDictDataRepRepository, DictDataRepRepository>();
            services.AddScoped<Domain.Device.Repositories.IRMSTaskRepository, RMSTaskRepository>();
            services.AddScoped<Domain.Device.Repositories.IRMSTaskHisRepository, RMSTaskHisRepository>();
            services.AddScoped<Domain.Device.Repositories.IRmsvehiclesRepository, RmsvehiclesRepository>();
            services.AddScoped<Domain.Device.Repositories.ICellCommonRepository, CellCommonRepository>();
            services.AddScoped<Domain.Device.Repositories.IRmsInstructionsRepository, RmsInstructionsRepository>();
            services.AddScoped<Domain.Device.Repositories.IWcsDevieRepository, WcsDevieRepository>();
            services.AddScoped<Domain.Device.Repositories.IRmsChangeLayerRepository, RmsChangeLayerRepository>();
            services.AddScoped<Domain.Device.Repositories.IV_DeviceMainRepository, V_DeviceMainRepository>();

            services.AddScoped<Kernel.ISiteMapRepository, Kernel.SiteMapRepository>();
            services.AddScoped<Kernel.IKernelRuntimeRepository, Kernel.KernelRepository>();
            services.AddScoped<Kernel.IDeviceTaskRepository, Kernel.DeviceTaskRepository>();
            services.AddScoped<Kernel.IKernelJobRepository, Kernel.KernelJobRepository>();
            services.AddScoped<Kernel.IBusinessTaskRepository, Kernel.BusinessTaskRepository>();
            services.AddScoped<Kernel.IKernelProjectionRepository, Kernel.KernelProjectionRepository>();
            services.AddScoped<Kernel.IKernelAuditRepository, Kernel.KernelAuditRepository>();
            services.AddScoped<Kernel.IKernelUserOpRepository, Kernel.KernelUserOpRepository>();

            // 内核持久化端口实现（2026-12-09 自 RCS.Domain.Kernel/Services 迁入）：单例适配器经 Seedwork 的 IBackgroundWorkUnit 在作用域内取上面的 Scoped 仓储，统一事务
            services.AddSingleton<Domain.Kernel.Runtime.ISiteMapService, Kernel.SiteMapService>();
            services.AddSingleton<Domain.Kernel.Runtime.IKernelStore, Kernel.PersistentKernelStore>();
            services.AddSingleton<Domain.Kernel.Runtime.IDeviceTaskStore, Kernel.PersistentDeviceTaskStore>();
            services.AddSingleton<Kernel.PersistentJobStore>();
            services.AddSingleton<Domain.Kernel.Runtime.IPersistentJobStore>(sp => sp.GetRequiredService<Kernel.PersistentJobStore>());
            services.AddSingleton<Domain.Kernel.Runtime.IJobStore>(sp => sp.GetRequiredService<Kernel.PersistentJobStore>());
            services.AddSingleton<Domain.Kernel.Runtime.IBusinessTaskPort, Kernel.BusinessTaskService>();
            services.AddSingleton<Domain.Kernel.Runtime.IKernelProjectionSink, Kernel.PersistentProjectionSink>();
            services.AddSingleton<Domain.Kernel.Runtime.IKernelAuditSink, Kernel.PersistentKernelAuditSink>();
            services.AddSingleton<Domain.Kernel.Runtime.IKernelUserOpLog, Kernel.PersistentUserOpLog>();
        }
    }
}
