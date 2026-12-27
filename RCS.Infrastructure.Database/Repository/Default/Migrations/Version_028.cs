using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// T_DEVICE_TASK.TASK_ERROR 从 100 个字加宽到 500 个字：发送检测有三四项不满足时，“为什么没发出去”超过 100 个字，写不进库，页面上看不到。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(28, "设备指令原因加宽")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_028 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF COL_LENGTH(N'dbo.T_DEVICE_TASK', N'TASK_ERROR') < 1000   -- 字节数：nvarchar(500) = 1000
    ALTER TABLE dbo.T_DEVICE_TASK ALTER COLUMN TASK_ERROR NVARCHAR(500) NULL;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_028（设备指令原因加宽）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
