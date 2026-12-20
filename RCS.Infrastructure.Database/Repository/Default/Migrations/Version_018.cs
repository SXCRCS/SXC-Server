using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 菜单“四向车指令记录”（/device/vcommandhis），排在“四向车工单记录”之后。
    /// 只加菜单，不给角色授权，授权在角色管理里勾选。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(18, "四向车指令记录菜单")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_018 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF NOT EXISTS (SELECT 1 FROM dbo.T_SYS_MENU WHERE MENU_PARAM = '/device/vcommandhis')
    INSERT INTO dbo.T_SYS_MENU (MENU_ID, MENU_PARENT_ID, MENU_TYPE, MENU_NAME, MENU_PARAM, MENU_ICON, MENU_MEDIA, MENU_FLAG, MENU_ORDER)
    SELECT MAX(MENU_ID) + 1, 0, 'Menu', N'shuttleCommandHistory.title', '/device/vcommandhis', 'list', 'monitor,tablet,mobile', 1,
           ISNULL((SELECT TOP 1 MENU_ORDER FROM dbo.T_SYS_MENU WHERE MENU_PARAM = '/device/rmstaskhis'), 0)
    FROM dbo.T_SYS_MENU WHERE MENU_PARENT_ID = 0;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_018（四向车指令记录菜单）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
