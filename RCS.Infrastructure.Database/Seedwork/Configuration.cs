using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Concurrent;
using System.Linq;

namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 数据库配置管理
    /// </summary>
    public static class Configuration
    {
        private static readonly ConcurrentDictionary<string, IDriver> drivers = new();

        /// <summary>
        /// Database 配置节：程序连库和迁移都从这里读，环境变量（如 Database__Default__ConnectionString）优先于文件，和主程序一致
        /// </summary>
        internal static IConfigurationSection Section() =>
            new ConfigurationBuilder().AddJsonFile("appsettings.json").AddEnvironmentVariables().Build().GetSection("Database");

        /// <summary>
        /// 配置数据库驱动
        /// </summary>
        /// <param name="config">AppSetting 中的配置节</param>
        public static IDriver Configure(string config)
        {
            config ??= string.Empty;
            if (!drivers.ContainsKey(config))
            {
                var section = Section();
                var param = (config == string.Empty ? section.GetChildren().First() : section.GetSection(config))
                    .GetChildren()
                    .ToDictionary(i => i.Key, i => i.Value);
                drivers.TryAdd(config, Activator.CreateInstance(Type.GetType(param["DriverClass"]), param["ConnectionString"]) as IDriver);
            }
            return drivers[config];
        }

        private static readonly Lazy<string> wmsDatabase = new(() =>
        {
            var section = Section();
            SqlConnectionStringBuilder Read(string name) => new(section[$"{name}:ConnectionString"] ?? throw new InvalidOperationException($"没有配 Database:{name}:ConnectionString。"));
            var (local, wms) = (Read("Default"), Read("Wms"));
            if (!string.Equals(local.DataSource, wms.DataSource, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Database:Wms 和 Database:Default 的服务器不一样（{wms.DataSource}、{local.DataSource}）。两个库的数据要在一次提交里写，必须在同一个 SQL Server 实例上，两处的服务器地址也要写成一样的。");
            }
            return wms.InitialCatalog.Length > 0 ? wms.InitialCatalog : throw new InvalidOperationException("Database:Wms:ConnectionString 里没有写库名（Initial Catalog）。");
        });

        /// <summary>
        /// WMS 库名。和本地库不在同一个 SQL Server 实例上就抛异常（启动时就查），不退回成两次提交
        /// </summary>
        public static string WmsDatabase => wmsDatabase.Value;
    }
}
