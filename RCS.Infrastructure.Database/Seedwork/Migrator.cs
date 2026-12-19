using FluentMigrator.Runner;
using FluentMigrator.Runner.Initialization;
using FluentMigrator.Runner.Processors;
using FluentMigrator.Runner.VersionTableInfo;
using Microsoft.Data.SqlClient;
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
                .AddEnvironmentVariables() // 与主程序一致：环境变量（如 Database__Default__ConnectionString）优先于文件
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
                        .Configure<RunnerOptions>(options => options.Tags = [item.Key])
                        // FluentMigrator 判断版本表是否存在时会吞掉超时异常并当作“不存在”，进而重复 CREATE TABLE __VERSION；
                        // 加长命令超时，避免库元数据被短暂锁住时误判
                        .Configure<ProcessorOptions>(options => options.Timeout = MigrationTimeout);
                    var serviceProvider = serviceCollection.BuildServiceProvider(false);
                    using var scope = serviceProvider.CreateScope();
                    // SQL Server：多个程序实例同时启动时用应用锁串行迁移，防止一个实例迁移中、另一个实例误判版本表不存在
                    using var migrationLock = item["MigrationType"].StartsWith("SqlServer") ? AcquireSqlServerLock(item["ConnectionString"]) : null;
                    scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
                }
            }
        }

        /// <summary>
        /// 迁移命令超时
        /// </summary>
        private static readonly TimeSpan MigrationTimeout = TimeSpan.FromMinutes(10);

        /// <summary>
        /// 获取 SQL Server 迁移应用锁（会话级，连接释放即解锁）
        /// </summary>
        private static SqlConnection AcquireSqlServerLock(string connectionString)
        {
            var connection = new SqlConnection(connectionString);
            try
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "DECLARE @r INT; EXEC @r = sp_getapplock @Resource = 'RCS_FLUENT_MIGRATOR', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = @timeout; SELECT @r;";
                command.Parameters.AddWithValue("@timeout", (int)MigrationTimeout.TotalMilliseconds);
                command.CommandTimeout = (int)MigrationTimeout.TotalSeconds + 30;
                var result = Convert.ToInt32(command.ExecuteScalar());
                if (result < 0)
                {
                    throw new Exception($"获取数据库迁移锁失败（sp_getapplock 返回 {result}），可能有其他程序实例长时间占用迁移。");
                }
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }
    }
}
