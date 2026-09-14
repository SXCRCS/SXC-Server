namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    [FluentMigrator.Migration(0, "初始化")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_000 : Migration
    {
        public override void Up()
        {
            ExecuteScripts(
                "T_SYS_PARAM@000.sql",
                "T_SYS_MENU@000.sql",
                "T_SYS_ROLE@000.sql",
                "T_SYS_ROLE_MENU@000.sql",
                "T_SYS_USER@000.sql",
                "T_SYS_USER_ROLE@000.sql",
                "T_SYS_USER_MESSAGE@000.sql",
                "T_SYS_SECURITY@000.sql",
                "T_SYS_SECURITY_LOG@000.sql",
                "T_SYS_LOG@000.sql",
                "T_INF_INPUT@000.sql",
                "T_INF_OUTPUT@000.sql",
                "T_INF_HIS@000.sql",
                "T_DEVICE_MAIN@000.sql",
                "T_DEVICE_ROUTE@000.sql",
                "T_DEVICE_TASK@000.sql",
                "T_DEVICE_ERROR@000.sql",
                "P_INIT@000.sql"
            );
        }
    }
}
