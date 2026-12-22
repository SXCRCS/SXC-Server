using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kean.Infrastructure.Connection
{
    /// <summary>
    /// 依赖注入
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Infrastructure.Connection.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            services.AddSingleton<Domain.Identity.Connections.ISocketConnection, IdentitySocketConnection>();
            services.AddSingleton<Domain.Message.Connections.ISocketConnection, MessageSocketConnection>();
            services.AddSingleton<Domain.Device.Connections.ISocketConnection, MonitorSocketConnection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcConnection, SiemensPlcConnection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical1Connection, SiemensPlcVehical1Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical2Connection, SiemensPlcVehical2Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical3Connection, SiemensPlcVehical3Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical4Connection, SiemensPlcVehical4Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical5Connection, SiemensPlcVehical5Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical6Connection, SiemensPlcVehical6Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical7Connection, SiemensPlcVehical7Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical8Connection, SiemensPlcVehical8Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical9Connection, SiemensPlcVehical9Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical10Connection, SiemensPlcVehical10Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical11Connection, SiemensPlcVehical11Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical12Connection, SiemensPlcVehical12Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical13Connection, SiemensPlcVehical13Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical14Connection, SiemensPlcVehical14Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical15Connection, SiemensPlcVehical15Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical16Connection, SiemensPlcVehical16Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical17Connection, SiemensPlcVehical17Connection>();
            services.AddSingleton<Domain.Device.Connections.SiemensPlcVehical18Connection, SiemensPlcVehical18Connection>();
            services.AddSingleton<Domain.Device.Connections.GalaxisTcpConnection, GalaxisTcpConnection>();

            // shk：提升机换层服务（无状态单步，唯一写提升机 DB1 的地方），设备域人工操作与内核共用一个实例
            services.AddSingleton<Lifts.LiftService>();
            services.AddSingleton<Domain.Device.Lifts.ILiftOperator>(sp => sp.GetRequiredService<Lifts.LiftService>());

            // 调度内核设备/提升机/前端适配实现（自 Domain.Device 迁入基础设施连接层，彻底切断 Domain.Device → Domain.Kernel 引用）
            services.TryAddSingleton(new Kernel.Galaxis.GalaxisOptions());
            services.AddSingleton<Domain.Kernel.Vehicles.IVehicleLinkProvider, Kernel.GalaxisVehicleLinkProvider>();
            services.AddSingleton<Domain.Kernel.Vehicles.IVehicleModelProvider, Kernel.GalaxisFourWayModelProvider>();
            services.AddSingleton<Domain.Kernel.Vehicles.ILiftServiceProvider, Kernel.LiftServiceProvider>();
            services.AddSingleton<Domain.Kernel.Runtime.IStationCheckPort, Kernel.StationCheckProvider>();
            services.AddSingleton<Domain.Kernel.Connections.IKernelFrontendNotifier, Kernel.KernelFrontendNotifier>();
        }
    }
}
