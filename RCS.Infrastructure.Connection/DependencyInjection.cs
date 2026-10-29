using Microsoft.Extensions.DependencyInjection;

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
        }
    }
}
