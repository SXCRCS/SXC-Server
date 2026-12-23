using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 避让统计表加停等秒数 hold_seconds、排队秒数 queue_seconds，和退让耽误分开记；以前的行是 0。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(24, "避让统计加停等和排队")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_024 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF COL_LENGTH(N'dbo.evasion_stat', N'hold_seconds') IS NULL
    ALTER TABLE dbo.evasion_stat ADD hold_seconds FLOAT NOT NULL CONSTRAINT DF_evasion_stat_hold DEFAULT 0, queue_seconds FLOAT NOT NULL CONSTRAINT DF_evasion_stat_queue DEFAULT 0;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_024（避让统计加停等和排队）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
