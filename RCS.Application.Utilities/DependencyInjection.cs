using Kean.Application.Utilities.Implements;
using Kean.Application.Utilities.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Pluralize.NET;

namespace Kean.Application.Utilities
{
    /// <summary>
    /// 依赖注入
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Application.Utilities.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            // AutoMapper
            services.AddAutoMapper(typeof(AutoMapper));

            // Tools
            services.AddSingleton<IPluralize, Pluralizer>();

            // Services
            services.AddScoped<ICrudService, CrudService>();
        }
    }
}
