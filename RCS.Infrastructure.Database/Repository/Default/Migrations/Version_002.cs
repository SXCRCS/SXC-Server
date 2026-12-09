using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk：调度内核线 C 迁移：v0.4 §3.6 静态定义表（site_config、cell、lane、lane_cell、zone、zone_cell、resource_definition）
    /// shk：+ 多层补列（vehicle_runtime.req_goal_layer、route_step.fixed_sec）、索引、表 / 列说明。
    /// shk：三个脚本都可重复执行，只新建 / 加可空列；只支持 SqlServer，其它库类型直接报错【迁移方案§2.3.9 / §2.3.10】
    /// </summary>
    [FluentMigrator.Migration(2, "调度内核线C静态定义与多层")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_002 : Migration
    {
        // shk：内嵌脚本资源前缀（与 Version_001 同一规则）【迁移方案§2.3.9】
        private static readonly string ScriptPrefix =
            $"{typeof(Version_002).Assembly.GetName().Name}.Repository.Default.Migrations.Scripts.SqlServer.";

        public override void Up()
        {
            var sqlServer = IfDatabase("SqlServer").Execute;
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_TABLES@002.sql");
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_INDEXES@002.sql");
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_COMMENTS@002.sql");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_002（调度内核线 C 静态定义）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
