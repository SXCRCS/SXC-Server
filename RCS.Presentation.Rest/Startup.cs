using Kean.Infrastructure.Hangfire;
using Kean.Infrastructure.SignalR;
using Kean.Presentation.Rest.Backgrounds;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;
using System;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 应用程序启动类
    /// </summary>
    public class Startup(IConfiguration configuration)
    {
        /// <summary>
        /// 依赖注入
        /// </summary>
        private static IServiceCollection DependencyInject(IServiceCollection services) => services
            .Add<Infrastructure.Connection.DependencyInjection>()
            .Add<Infrastructure.Database.DependencyInjection>()
            .Add<Infrastructure.Interface.DependencyInjection>()
            .Add<Infrastructure.NoSql.DependencyInjection>()
            .Add<Infrastructure.Repository.DependencyInjection>()
            .Add<Domain.Seedwork.DependencyInjection>()
            .Add<Domain.App.DependencyInjection>()
            .Add<Domain.Basic.DependencyInjection>()
            .Add<Domain.Device.DependencyInjection>()
            // shk：调度内核领域（命令 / 处理器、KernelHost）；Kernel:Mode = Off 时只注册不启动【迁移方案§2.3.12 E-1】
            .Add<Domain.Kernel.DependencyInjection>()
            .Add<Domain.Identity.DependencyInjection>()
            .Add<Domain.Interface.DependencyInjection>()
            .Add<Domain.Message.DependencyInjection>()
            .Add<Application.Command.DependencyInjection>()
            .Add<Application.Query.DependencyInjection>()
            .Add<Application.Utilities.DependencyInjection>();

        /// <summary>
        /// 将服务添加到容器
        /// </summary>
        public void ConfigureServices(IServiceCollection services) =>
            DependencyInject(services
                // shk：先按 appsettings 的 Kernel 节注册绑定好的内核配置（内核领域与仓储里的 TryAdd 默认值就不会生效）【迁移方案§2.3.12 E-1】
                .AddSingleton(configuration.GetSection("Kernel").Get<Domain.Kernel.KernelOptions>() ?? new Domain.Kernel.KernelOptions())
                .AddSingleton(configuration.GetSection("Kernel:Galaxis").Get<Domain.Device.Vehicles.Galaxis.GalaxisOptions>() ?? new Domain.Device.Vehicles.Galaxis.GalaxisOptions())
                .AddSwaggerGen(options =>
                {
                    options.OperationFilter<SwaggerFilter>();
                    options.CustomSchemaIds(_ => Guid.NewGuid().ToString("N"));
                    options.OrderActionsBy(a => a.RelativePath);
                    options.SwaggerDoc(configuration["Swagger:Version"], configuration.GetSection("Swagger").Get<OpenApiInfo>());
                })
                .AddCors(options =>
                {
                    options.AddDefaultPolicy(policy =>
                    {
                        policy.WithOrigins(configuration["AllowedOrigins"].Split(';'))
                            .AllowAnyHeader()
                            .AllowAnyMethod()
                            .AllowCredentials();
                    });
                })
                .AddBackground(options =>
                {
                    options.Host<InitDictdateBackground>();
                    // 穿梭板 TCP 通讯后台：连接归原程序（建立 / 接收 / ACK / 关闭），内核只经 TcpVehicleGateway 入队；Kernel:Mode = Off 时不打开，保持迁移前行为。须排在 KernelBackground 之前，内核启动时会校验链路已在监听
                    options.Host<GalaxisTcpBackground>();
                    // 调度内核后台（Mode = Off 直接返回）
                    options.Host<KernelBackground>();
                    ////输送机
                    //options.Host<SiemensPlcBackground>();
                    //1021 车 LJ3
                    options.Host<SiemensPlcVehical1Background>();
                    //22
                    options.Host<SiemensPlcVehical2Background>();
                    //1023
                    options.Host<SiemensPlcVehical3Background>();
                    //24  
                    options.Host<SiemensPlcVehical4Background>();
                    ////1025
                    options.Host<SiemensPlcVehical5Background>();
                    //1026
                    options.Host<SiemensPlcVehical6Background>();
                    //27
                    options.Host<SiemensPlcVehical7Background>();
                    //28
                    options.Host<SiemensPlcVehical8Background>();
                    //29  
                    options.Host<SiemensPlcVehical9Background>();
                    //30
                    options.Host<SiemensPlcVehical10Background>();
                    //31
                    options.Host<SiemensPlcVehical11Background>();
                    //32
                    options.Host<SiemensPlcVehical12Background>();
                    //33
                    options.Host<SiemensPlcVehical13Background>();
                    //34 
                    options.Host<SiemensPlcVehical14Background>();
                    //35
                    options.Host<SiemensPlcVehical15Background>();
                    //36
                    options.Host<SiemensPlcVehical16Background>();
                    //37
                    options.Host<SiemensPlcVehical17Background>();
                    //38
                    options.Host<SiemensPlcVehical18Background>();
                })
                .AddHangfire(options =>
                {
                    //ok 获取IOC 100%  LJ3 拆分任务
                    options.RecurringJobs.Add<Jobs.InstructionGenerateJob>();

                    //1.获取 IO_CONTROL  到  T_DEVICE_TASK 直接拆分成指令
                    options.RecurringJobs.Add<Jobs.AutoGetManageTaskJob>();

                    ////生成其他路径的方法 ok
                    options.RecurringJobs.Add<Jobs.AutoCheckOtherRouteTaskJob>();
                    options.RecurringJobs.Add<Jobs.AutoChangeLayerTaskJob>();



                    //////ok  自动充电 LJ3 测试
                    options.RecurringJobs.Add<Jobs.AutoBatteyTaskJob>();


                    //////ok lj3 测试20260523
                    options.RecurringJobs.Add<Jobs.AutoFinishInstructionTaskJob>();
                    ////lj3 测试 20260523
                    options.RecurringJobs.Add<Jobs.AutoFinishRmsTaskJob>();



                    //////ok  
                    options.RecurringJobs.Add<Jobs.AutoDealSelectRmsTaskJob>();
                    ////ok
                    options.RecurringJobs.Add<Jobs.RmsUpToGetGoodsTaskJob>();
                    options.RecurringJobs.Add<Jobs.AutoCheckDeathLockJob>();


                    //////ok  lj3 测试20260523
                    options.RecurringJobs.Add<Jobs.RmsTaskScheduleJob>();
                    //////ok lj3 测试 20260523
                    options.RecurringJobs.Add<Jobs.RmsInstructionsScheduleJob>();

                    //////Send Conveyor ok  100% lJ3测试
                    options.RecurringJobs.Add<Jobs.InstructionSendJob>();
                    ////okLJ3
                    options.RecurringJobs.Add<Jobs.InstructionCompleteJob>();
                    ////////ok
                    ////options.RecurringJobs.Add<Jobs.AutoEmptyApplyTaskJob>();



                    ////////安全门;
                    //options.RecurringJobs.Add<Jobs.AutoSafeDoorJob>();


                    //////非新松WMS 处理接口用
                    //options.RecurringJobs.Add<Jobs.WcsApplyJob>();
                    //options.RecurringJobs.Add<Jobs.WcsReportStatus>();
                    //options.RecurringJobs.Add<Jobs.InFirstMyAmJob>();


                })
                .AddSignalR(options =>
                {
                    options.Hubs.Add<Hubs.IdentityHub>();
                    options.Hubs.Add<Hubs.MessageHub>();
                    options.Hubs.Add<Hubs.MonitorHub>();
                })
                .AddControllers(options =>
                {
                    options.Filters.Add<ActionFilter>();
                    options.Filters.Add<ExceptionFilter>();
                    options.InputFormatters.Add(new TextPlainInputFormatter());
                }))
            .Startup();

        /// <summary>
        /// 配置 HTTP 请求管道
        /// </summary>
        public void Configure(IApplicationBuilder app) => app
            .UseHangfire()
            .UseSwagger()
            .UseRouting()
            .UseCors()
            .UseBlacklist()
            .UseAuthentication()
            .UseEndpoints(endpoints =>
            {
                endpoints.MapControllers();
                endpoints.MapHubs();
            });
    }
}
