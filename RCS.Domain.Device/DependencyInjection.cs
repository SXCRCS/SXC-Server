using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kean.Domain.Device
{
    /// <summary>
    /// 依赖注入
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Domain.Device.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            services.AddDomain();

            services.AddAutoMapper(typeof(AutoMapper));

            services.AddScoped<Shared.IDeviceService, SharedService>();

            // 充电任务写入辅助（OPC 充电结束与人工跨层入口使用）
            services.AddScoped<States.AutoBettey>();

            // 整个应用生命周期只创建一个实例
            services.AddSingleton<States.MDevice>();

            // 单例
            services.AddSingleton<States.CommonOption>();

            // 设备内存状态单例
            services.AddSingleton<States.CGetInfo>();

            // OPC 车辆热态 Store（AutoReceiveFour 写入）
            services.AddSingleton<States.VehicleRuntimeStore>();
            // 占格统一入口（AutoReceiveFour 使用）
            services.AddScoped<States.CellLeaseService>();

            // guid
            services.AddSingleton<States.GuidS>();
        }
    }
}
