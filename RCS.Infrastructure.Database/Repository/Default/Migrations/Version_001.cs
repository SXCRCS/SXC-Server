using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk：调度内核线 B 迁移：建线 B 用到的 12 张内核表与 2 个序列（列按《数据库设计-表结构-v0.5》）、索引、表 / 列说明。
    /// shk：三个脚本都可重复执行（先判断是否存在），只新建、不改旧表；旧表加列按线后移到 Version_002+（2026-12-07 用户决定）。
    /// shk：只支持 SqlServer（主程序当前库）；配置成其它库直接报错说明不支持，不静默跳过【迁移方案§2.3.4】
    /// </summary>
    [FluentMigrator.Migration(1, "调度内核线B建表")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_001 : Migration
    {
        // shk：内嵌脚本资源前缀（与基类 ExecuteScripts 同一命名规则：程序集名.Repository.Default.Migrations.Scripts.库类型.文件名）【迁移方案§2.3.4】
        private static readonly string ScriptPrefix =
            $"{typeof(Version_001).Assembly.GetName().Name}.Repository.Default.Migrations.Scripts.SqlServer.";

        public override void Up()
        {
            // shk：顺序：建表与序列 → 索引 → 表 / 列说明【迁移方案§2.3.4】
            var sqlServer = IfDatabase("SqlServer").Execute;
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_TABLES@001.sql");
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_INDEXES@001.sql");
            sqlServer.EmbeddedScript(ScriptPrefix + "KERNEL_COMMENTS@001.sql");
            // shk：非 SqlServer 库：明确报错（内核表的筛选唯一索引、DATETIME2、SEQUENCE 写法都是 SqlServer 专用）【迁移方案§2.3.4】
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_001（调度内核线 B 建表）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
