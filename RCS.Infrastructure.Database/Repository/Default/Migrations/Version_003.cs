using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk：调度内核线 E 迁移：作业库真源 kernel_job（2026-12-08 用户选定，取代 rms_tasks 扩展列 + job_claim）、outbox_msg、wcs_user_op、vehicle_occupancy，
    /// shk：+ rms_tasks.job_id、索引、表 / 列说明。三个脚本都可重复执行，只新建 / 加可空列；只支持 SqlServer，其它库类型直接报错【迁移方案§2.3.12 E-2】
    /// </summary>
    [FluentMigrator.Migration(3, "调度内核线E作业库与投影")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_003 : Migration
    {
        // shk：内嵌脚本资源前缀（与 Version_001 / 002 同一规则）【迁移方案§2.3.12 E-2】
        private static readonly string ScriptPrefix =
            $"{typeof(Version_003).Assembly.GetName().Name}.Repository.Default.Migrations.Scripts.SqlServer.";

        public override void Up()
        {
            var sqlServer = IfDatabase("SqlServer").Execute;
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_TABLES@003.sql");
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_INDEXES@003.sql");
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_COMMENTS@003.sql");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_003（调度内核线 E 作业库与投影）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
