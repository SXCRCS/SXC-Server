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
            services.AddScoped<Domain.Device.Repositories.ICellCommonRepository, CellCommonRepository>();
            services.AddScoped<Domain.Device.Repositories.IRmsChangeLayerRepository, RmsChangeLayerRepository>();
            services.AddScoped<Domain.Device.Repositories.IV_DeviceMainRepository, V_DeviceMainRepository>();

            services.AddScoped<Domain.Kernel.Repositories.ISiteMapRepository, Kernel.SiteMapRepository>();
            services.AddScoped<Domain.Kernel.Repositories.IKernelRuntimeRepository, Kernel.KernelRepository>();
            services.AddScoped<Domain.Kernel.Repositories.IDeviceTaskRepository, Kernel.DeviceTaskRepository>();
            services.AddScoped<Domain.Kernel.Repositories.IKernelJobRepository, Kernel.KernelJobRepository>();
            services.AddScoped<Domain.Kernel.Repositories.IBusinessTaskRepository, Kernel.BusinessTaskRepository>();
            services.AddScoped<Domain.Kernel.Repositories.IKernelProjectionRepository, Kernel.KernelProjectionRepository>();
            services.AddScoped<Domain.Kernel.Repositories.IKernelAuditRepository, Kernel.KernelAuditRepository>();
            services.AddScoped<Domain.Kernel.Repositories.IKernelUserOpRepository, Kernel.KernelUserOpRepository>();
        }
    }
}
