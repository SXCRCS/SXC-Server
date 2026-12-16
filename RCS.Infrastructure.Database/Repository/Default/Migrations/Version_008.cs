using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk 2026-12-16：T_DEVICE_ROUTE 加 ROUTE_CHECK（发送检测表达式，如 J12004;L-12004;D-12033.4.0）。
    /// 发这条边上的动作前检查；穿梭车取货时再加查紧跟的送货边。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(8, "路由边发送检测表达式")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_008 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'ROUTE_CHECK') IS NULL
BEGIN
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD ROUTE_CHECK NVARCHAR(500) NULL;
END;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_008（路由边发送检测表达式）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
