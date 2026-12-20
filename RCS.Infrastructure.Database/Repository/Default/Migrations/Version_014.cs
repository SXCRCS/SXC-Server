using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 菜单“历史申请记录”（/device/applyhis）。只加菜单，不给角色授权，授权在角色管理里勾选。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(14, "历史申请记录菜单")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_014 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM dbo.T_SYS_MENU WHERE MENU_PARAM = '/device/applyhis')
    INSERT INTO dbo.T_SYS_MENU (MENU_ID, MENU_PARENT_ID, MENU_TYPE, MENU_NAME, MENU_PARAM, MENU_ICON, MENU_MEDIA, MENU_FLAG, MENU_ORDER)
    SELECT MAX(MENU_ID) + 1, 0, 'Menu', N'applyHistory.title', '/device/applyhis', 'timeline', 'monitor,tablet,mobile', 1, 0
    FROM dbo.T_SYS_MENU WHERE MENU_PARENT_ID = 0;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_014（历史申请记录菜单）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
