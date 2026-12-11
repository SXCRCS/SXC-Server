using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk：【P0-A】移动请求账本与认领关闭 fence 持久化迁移：新建 claim_fence，改造 move_request（job_id / claim_version 改可空、reject_reason 加宽、
    /// shk：加 outcome / cancel_requested / detail）、索引、表 / 列说明。三个脚本都可重复执行；只支持 SqlServer，其它库类型直接报错
    /// </summary>
    [FluentMigrator.Migration(6, "调度内核移动请求账本与认领关闭fence")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_006 : Migration
    {
        // shk：内嵌脚本资源前缀（与 Version_001 / 002 / 003 同一规则）
        private static readonly string ScriptPrefix =
            $"{typeof(Version_006).Assembly.GetName().Name}.Repository.Default.Migrations.Scripts.SqlServer.";

        public override void Up()
        {
            var sqlServer = IfDatabase("SqlServer").Execute;
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_TABLES@004.sql");
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_INDEXES@004.sql");
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_COMMENTS@004.sql");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_006（调度内核移动请求账本与认领关闭 fence）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
