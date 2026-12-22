using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// T_DEVICE_ROUTE 新增启停与健康两组最近状态变化记录列（均为可空，只在值真正变化时写入）。
    /// 可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(22, "路径状态变化记录")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_022 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'FLAG_CHANGED_AT') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD FLAG_CHANGED_AT DATETIME NULL;
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'FLAG_CHANGE_SOURCE') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD FLAG_CHANGE_SOURCE VARCHAR(20) NULL;
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'FLAG_CHANGED_BY') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD FLAG_CHANGED_BY VARCHAR(64) NULL;
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'FLAG_CHANGE_DEVICE') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD FLAG_CHANGE_DEVICE VARCHAR(64) NULL;
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'HEALTH_CHANGED_AT') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD HEALTH_CHANGED_AT DATETIME NULL;
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'HEALTH_CHANGE_DEVICE') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD HEALTH_CHANGE_DEVICE VARCHAR(64) NULL;
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'HEALTH_CHANGE_STATE') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD HEALTH_CHANGE_STATE VARCHAR(20) NULL;
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'HEALTH_CHANGE_ERROR') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD HEALTH_CHANGE_ERROR INT NULL;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_022（路径状态变化记录）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
