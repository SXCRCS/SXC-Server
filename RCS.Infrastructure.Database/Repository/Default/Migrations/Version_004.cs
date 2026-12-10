using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 场地格有向边（allowed_out）与空载禁入（empty_no_entry）列迁移（幂等内联 SQL，仅支持 SqlServer）
    /// </summary>
    [FluentMigrator.Migration(4, "场地格有向边与空载禁入列")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_004 : Migration
    {
        public override void Up()
        {
            var sqlServer = IfDatabase("SqlServer").Execute;
            sqlServer.Sql(@"
IF COL_LENGTH(N'dbo.cell', N'allowed_out') IS NULL
    ALTER TABLE dbo.cell ADD allowed_out TINYINT NOT NULL CONSTRAINT DF_cell_allowed_out DEFAULT 15;
IF COL_LENGTH(N'dbo.cell', N'empty_no_entry') IS NULL
    ALTER TABLE dbo.cell ADD empty_no_entry BIT NOT NULL CONSTRAINT DF_cell_empty_no_entry DEFAULT 0;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_004（场地格有向边与空载禁入列）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
