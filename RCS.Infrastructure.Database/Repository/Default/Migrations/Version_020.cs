using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 避让统计表 evasion_stat：按路段、按天记退让次数、耽误秒数、相向次数和两个方向经过的车次。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(20, "避让统计表")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_020 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF OBJECT_ID(N'dbo.evasion_stat', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.evasion_stat (
        stat_id BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_evasion_stat PRIMARY KEY,
        site_id VARCHAR(32) NOT NULL,
        stat_date DATE NOT NULL,
        segment_cell INT NOT NULL,
        one_way BIT NOT NULL,
        evades INT NOT NULL,
        delay_seconds FLOAT NOT NULL,
        head_on INT NOT NULL,
        forward_count INT NOT NULL,
        backward_count INT NOT NULL
    );
    CREATE UNIQUE INDEX UX_evasion_stat_day ON dbo.evasion_stat (site_id, stat_date, segment_cell, one_way);
END;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_020（避让统计表）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
