using Kean.Application.Query.Implements;
using Kean.Application.Query.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace Kean.Application.Query
{
    /// <summary>
    /// 依赖注入
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Application.Query.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            // AutoMapper
            services.AddAutoMapper(typeof(AutoMapper));

            // Services
            services.AddScoped<IAppService, AppService>();
            services.AddScoped<IBasicService, BasicService>();
            services.AddScoped<IDeviceService, DeviceService>();
            services.AddScoped<IIdentityService, IdentityService>();
            services.AddScoped<IInterfaceService, InterfaceService>();
            services.AddScoped<IMessageService, MessageService>();
            services.AddScoped<IKernelQueryService, KernelQueryService>();
            services.AddScoped<IKernelDeviceTaskQuery, KernelDeviceTaskQuery>();
            services.AddScoped<IWebReadSite, WebReadSite>();
            services.AddScoped<IAlarmRecordsQuery, AlarmRecordsQuery>();
            services.AddScoped<IAlarmAnalysisReadModel, AlarmAnalysisReadModel>();
            services.AddScoped<IAlarmAnalysisQuery, AlarmAnalysisQuery>();
            services.AddScoped<IHistoryQuery, HistoryQuery>();
            services.AddScoped<IBusinessFlowQuery, BusinessFlowQuery>();
            services.AddScoped<IKernelFlowQuery, KernelFlowQuery>();
            services.AddScoped<IDailyTaskReadModel, DailyTaskReadModel>();
            services.AddScoped<IDailyTaskQuery, DailyTaskQuery>();
            services.AddScoped<IRouteCorridorQuery, RouteCorridorQuery>();
            services.AddScoped<IWmsSimulationQuery, WmsSimulationQuery>();
        }
    }
}
