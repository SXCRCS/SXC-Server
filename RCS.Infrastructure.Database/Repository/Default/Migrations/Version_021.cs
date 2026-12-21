using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 菜单“避让热点”（/device/evasion），页面上排在“报警记录”下面；避让统计表补路段两头的格码、没处退的次数、系统建议。
    /// 只加菜单，不给角色授权，授权在角色管理里勾选。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(21, "避让热点页面")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_021 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF COL_LENGTH(N'dbo.evasion_stat', N'advice') IS NULL
    ALTER TABLE dbo.evasion_stat ADD from_code VARCHAR(50) NULL, to_code VARCHAR(50) NULL, no_spot INT NOT NULL CONSTRAINT DF_evasion_stat_no_spot DEFAULT 0, advice VARCHAR(200) NULL;
IF NOT EXISTS (SELECT 1 FROM dbo.T_SYS_MENU WHERE MENU_PARAM = '/device/evasion')
    INSERT INTO dbo.T_SYS_MENU (MENU_ID, MENU_PARENT_ID, MENU_TYPE, MENU_NAME, MENU_PARAM, MENU_ICON, MENU_MEDIA, MENU_FLAG, MENU_ORDER)
    SELECT MAX(MENU_ID) + 1, 0, 'Menu', N'evasionHotspot.title', '/device/evasion', 'fire', 'monitor,tablet,mobile', 1,
           ISNULL((SELECT TOP 1 MENU_ORDER FROM dbo.T_SYS_MENU WHERE MENU_PARAM = '/device/alarms'), 0)
    FROM dbo.T_SYS_MENU WHERE MENU_PARENT_ID = 0;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_021（避让热点页面）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
