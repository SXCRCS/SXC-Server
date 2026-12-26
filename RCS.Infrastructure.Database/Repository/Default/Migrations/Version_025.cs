using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 充电记录表加 finished（正常充完）：中途被叫走、换桩、取消的充电也写结束时间，靠它区分。以前只有正常充完的才写结束时间，按这个补旧数据。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(25, "充电记录加是否正常充完")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_025 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF COL_LENGTH(N'dbo.vehicle_charge', N'finished') IS NULL
BEGIN
    ALTER TABLE dbo.vehicle_charge ADD finished BIT NOT NULL CONSTRAINT DF_vehicle_charge_finished DEFAULT 0;
    EXEC(N'UPDATE dbo.vehicle_charge SET finished = 1 WHERE end_utc IS NOT NULL');
END
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_025（充电记录加是否正常充完）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
