using Microsoft.AspNetCore.Builder;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System.IO;

namespace Kean.Presentation.Rest
{
    /// <summary>
    /// ApplicationBuilder 扩展方法
    /// </summary>
    public static class ApplicationBuilderExtensions
    {
        internal static bool SimulationEnabled(this System.IServiceProvider services)
        {
            var settings = services.GetRequiredService<IConfiguration>().GetSection("Kernel:Simulation");
            return services.GetRequiredService<IHostEnvironment>().IsDevelopment()
                && settings.GetValue<bool>("Enabled") && settings.GetValue<bool>("AllowReset")
                && settings.GetValue<bool>("BackupBeforeReset");
        }

        /// <summary>
        /// 注册 Swagger 及 UI 中间件
        /// </summary>
        /// <param name="app">应用程序管道</param>
        /// <returns>应用程序管道</returns>
        public static IApplicationBuilder UseSwagger(this IApplicationBuilder app) => app
                .UseSwagger(options => options.RouteTemplate = "api/{documentName}/swagger.json")
                .UseSwaggerUI(options =>
                {
                    options.RoutePrefix = "api";
                    options.HeadContent = "<style>.topbar,.url{display:none;}</style>";
                    if (app.ApplicationServices.SimulationEnabled())
                    {
                        using var reader = new StreamReader(typeof(Startup).Assembly.GetManifestResourceStream("SimulationReset.js"));
                        options.HeadContent += "<script>" + reader.ReadToEnd() + "</script>";
                    }
                    options.DefaultModelsExpandDepth(-1);
                });

        /// <summary>
        /// 注册身份验证中间件
        /// </summary>
        /// <param name="app">应用程序管道</param>
        /// <returns>应用程序管道</returns>
        public static IApplicationBuilder UseAuthentication(this IApplicationBuilder app) => 
            app.UseMiddleware<AuthenticationMiddleware>();

        /// <summary>
        /// 注册黑名单中间件
        /// </summary>
        /// <param name="app">应用程序管道</param>
        /// <returns>应用程序管道</returns>
        public static IApplicationBuilder UseBlacklist(this IApplicationBuilder app) => 
            app.UseMiddleware<BlacklistMiddleware>();
    }
}
