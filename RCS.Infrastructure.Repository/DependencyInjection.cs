using Kean.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;   // shk：TryAddSingleton【迁移方案§2.3.5】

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

            // shk：调度内核仓储（线 B）：内核是单例，实现类注册为单例，每个写组内部用 IServiceScopeFactory 开作用域取 IDefaultDb（一个写组一个事务）；
            // shk：只是注册，内核由线 E 的 KernelBackground 按 Kernel:Mode 创建，Mode=Off（默认）时没有人解析它们，主程序行为不变【迁移方案§2.3.5】
            services.TryAddSingleton(new Domain.Kernel.KernelOptions());
            services.AddSingleton<Domain.Kernel.Repositories.IKernelStore, Kernel.KernelRepository>();
            services.AddSingleton<Domain.Kernel.Repositories.IDeviceTaskStore, Kernel.DeviceTaskRepository>();
            services.AddSingleton<Domain.Kernel.Repositories.IKernelAuditSink, Kernel.KernelAuditRepository>();
            // shk：线 C 场地地图仓储（WCS_CELL + 字典 → 多层地图 → 发布 / 加载）；同样只注册，线 E 宿主启动时调用【迁移方案§2.3.9】
            services.AddSingleton<Domain.Kernel.Repositories.ISiteMapRepository, Kernel.SiteMapRepository>();
            // shk：线 E-2 作业库（kernel_job 写穿 + 内存镜像）：同一个单例同时按 IJobStore / IPersistentJobStore 提供（组装时先 BindClock、Load，再交给派车执行器）【迁移方案§2.3.12 E-2】
            services.AddSingleton<Kernel.KernelJobRepository>();
            services.AddSingleton<Domain.Kernel.Repositories.IPersistentJobStore>(sp => sp.GetRequiredService<Kernel.KernelJobRepository>());
            services.AddSingleton<Domain.Kernel.Repositories.IJobStore>(sp => sp.GetRequiredService<Kernel.KernelJobRepository>());
            // shk：线 E-3 业务桥接的业务表仓储（rms_tasks / 货位 / IO_CONTROL / T_DEVICE_TASK，复用旧仓储；每次调用自开作用域 + 工作单元）【迁移方案§2.3.12 E-3】
            services.AddSingleton<Domain.Kernel.Repositories.IBusinessTaskRepository, Kernel.BusinessTaskRepository>();
            // shk：线 E-4 投影输出（rms_vehicles / 锁格 / vehicle_occupancy / 推前端）【迁移方案§2.3.12 E-4】
            services.AddSingleton<Domain.Kernel.Repositories.IKernelProjectionSink, Kernel.KernelProjectionRepository>();
            // shk：线 E-4 内核人工操作记录（wcs_user_op）【迁移方案§2.3.12 E-4】
            services.AddSingleton<Domain.Kernel.Repositories.IKernelUserOpLog, Kernel.KernelUserOpRepository>();
        }
    }
}
