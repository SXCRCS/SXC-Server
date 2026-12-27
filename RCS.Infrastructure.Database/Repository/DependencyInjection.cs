using Kean.Infrastructure.Database.Repository;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Wms;
using Microsoft.Extensions.DependencyInjection;

namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 依赖注入
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Infrastructure.Database.Repository.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            _ = Configuration.WmsDatabase; // WMS 库和本地库不在同一个实例上，启动就报错
            Migrator.Build(); // 构建迁移器
            services.AddScoped<IDatabaseCollection, DatabaseCollection>(); // 数据库集合注入
            services.AddScoped<IDefaultDb, DefaultDb>(); // 默认库
            services.AddScoped<IWmsDb, WmsDb>(); // WMS 库
        }
    }
}
