using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 四向车任务历史加两个索引：按控制单找（删设备指令时留痕要查作业号）、按作业号找（历史页面）。历史留 90 天，不加就要整表扫。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(27, "四向车任务历史索引")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_027 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF OBJECT_ID(N'dbo.rms_tasks_his', N'U') IS NOT NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.rms_tasks_his') AND name = N'IX_rms_tasks_his_order')
        CREATE INDEX IX_rms_tasks_his_order ON dbo.rms_tasks_his (Relative_task_no, Task_no) INCLUDE (job_id);
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.rms_tasks_his') AND name = N'IX_rms_tasks_his_job')
        CREATE INDEX IX_rms_tasks_his_job ON dbo.rms_tasks_his (job_id);
END
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_027（四向车任务历史索引）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
