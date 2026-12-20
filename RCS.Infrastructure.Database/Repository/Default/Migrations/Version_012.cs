namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk 2026-12-19：指令状态去掉 ReadyAm（第三方选点）。留在该状态的指令改回 Ready，由正常发送流程接着做；
    /// 不改的话程序不认识这个状态，读指令表会报错。
    /// </summary>
    [FluentMigrator.Migration(12, "指令状态去掉 ReadyAm")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_012 : Migration
    {
        public override void Up()
        {
            Update.Table("T_DEVICE_TASK").Set(new { TASK_STATUS = "Ready" }).Where(new { TASK_STATUS = "ReadyAm" });
        }
    }
}
