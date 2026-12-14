using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OfficeOpenXml;
using Serilog;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// 应用程序入口
    /// 
    /// </summary>
    public class Program
    {
        /// <summary>
        /// 入口 宋泓锟的快速入口
        /// </summary>
        public static void Main(string[] args)
        {
            // 1.Program.Main() 启动
            //   ↓
            //2.Program 调用 UseStartup<Startup>()
            //   ↓
            //3.系统自动创建一个空的 IServiceCollection
            //   ↓
            //4.系统自动调用 Startup.ConfigureServices(services)
            //   ↓
            //5.ConfigureServices 调用 DependencyInject(services)
            //   ↓
            //6.DependencyInject 把所有项目的服务全部注册进 services
            //   ↓
            //7.系统 Build() → 把所有服务加载到内存
            //   ↓
            //8.Run() → 程序启动成功


            ExcelPackage.LicenseContext = LicenseContext.NonCommercial;
            // 响应体超过内存阈值时 ASP.NET Core 会写临时文件（默认 %TEMP%），本机 %TEMP% 偶发拒绝访问导致接口中断、前端报“无法连接到服务”；
            // 未显式配置 ASPNETCORE_TEMP 时改用程序目录下的 temp 目录
            if (string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("ASPNETCORE_TEMP")))
            {
                var tempPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "temp");
                System.IO.Directory.CreateDirectory(tempPath);
                System.Environment.SetEnvironmentVariable("ASPNETCORE_TEMP", tempPath);
            }
            CreateHostBuilder(args).Build().Run();
        }

        /// <summary>
        /// 初始化
        /// 构建一个host 构建器 IHostBuilder 负责定义WEB应用的配置（如配置文件，服务，中间件，日志）
        /// Serilog 结构化日志  以结构化键值对的形式保存 => 符合长远的日志系统
        /// 
        /// </summary>
        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .ConfigureAppConfiguration((_, builder) => builder.Add(new ConfigurationSource(builder.Build())))
                .ConfigureWebHostDefaults(webBuilder => webBuilder.UseStartup<Startup>())
                .UseSerilog((context, logger) => logger.ReadFrom.Configuration(context.Configuration));
    }
}
