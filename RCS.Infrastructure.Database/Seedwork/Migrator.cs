using FluentMigrator.Runner;
using FluentMigrator.Runner.Initialization;
using FluentMigrator.Runner.VersionTableInfo;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Reflection;

namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 数据库迁移器
    /// </summary>
    public static class Migrator
    {
        /// <summary>
        /// 构建数据库迁移器
        /// </summary>
        public static void Build()
        {
            foreach (var item in new ConfigurationBuilder()
                .AddJsonFile("appsettings.json")
                .Build()
                .GetSection("Database")
                .GetChildren())
            {
                Func<IMigrationRunnerBuilder, IMigrationRunnerBuilder> addDatabase = item["MigrationType"] switch
                {
                    null => null,
                    "SqlServer" => SqlServerRunnerBuilderExtensions.AddSqlServer,
                    "SqlServer2016" => SqlServerRunnerBuilderExtensions.AddSqlServer2016,
                    "SqlServer2014" => SqlServerRunnerBuilderExtensions.AddSqlServer2014,
                    "SqlServer2012" => SqlServerRunnerBuilderExtensions.AddSqlServer2012,
                    "SqlServer2008" => SqlServerRunnerBuilderExtensions.AddSqlServer2008,
                    "SqlServer2005" => SqlServerRunnerBuilderExtensions.AddSqlServer2005,
                    "SqlServer2000" => SqlServerRunnerBuilderExtensions.AddSqlServer2000,
                    "Oracle" => OracleRunnerBuilderExtensions.AddOracle,
                    "Oracle12C" => OracleRunnerBuilderExtensions.AddOracle12C,
                    ".Oracle" => OracleRunnerBuilderExtensions.AddDotConnectOracle,
                    ".Oracle12C" => OracleRunnerBuilderExtensions.AddDotConnectOracle12C,
                    "MySql8" => MySqlRunnerBuilderExtensions.AddMySql8,
                    "MySql5" => MySqlRunnerBuilderExtensions.AddMySql5,
                    "MySql4" => MySqlRunnerBuilderExtensions.AddMySql4,
                    "Postgres" => PostgresRunnerBuilderExtensions.AddPostgres,
                    "Postgres92" => PostgresRunnerBuilderExtensions.AddPostgres92,
                    "Postgres11" => PostgresRunnerBuilderExtensions.AddPostgres11_0,
                    "Postgres10" => PostgresRunnerBuilderExtensions.AddPostgres10_0,
                    _ => throw new Exception("意外的 MigrationType 值。")
                };
                if (addDatabase != null)
                {
                    var serviceCollection = new ServiceCollection()
                        .AddFluentMigratorCore()
                        .AddScoped<IVersionTableMetaData, VersionMetaData>()
                        .ConfigureRunner(builder => addDatabase(builder).WithGlobalConnectionString(item["ConnectionString"]).ScanIn(Assembly.GetExecutingAssembly()).For.Migrations().For.EmbeddedResources())
                        .Configure<RunnerOptions>(options => options.Tags = [item.Key]);
                    var serviceProvider = serviceCollection.BuildServiceProvider(false);
                    using var scope = serviceProvider.CreateScope();
                    serviceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
                }
            }
        }
    }
}
