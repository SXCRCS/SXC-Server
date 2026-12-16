using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk 2026-12-16：T_DEVICE_ROUTE 加 ROUTE_ACTION（动作配方，如 2、7;2、S6;E2，动作码 = 协议命令字）。
    /// 为空 = 按设备驱动默认拆分。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(9, "路由边动作配方")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_009 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'ROUTE_ACTION') IS NULL
BEGIN
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD ROUTE_ACTION NVARCHAR(100) NULL;
END;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_009（路由边动作配方）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
