using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// rms_tasks 的任务号索引改成唯一：两张单同号时，收尾会把两行一起删掉，丢一张单。原索引的包含列照旧保留（按任务号取进度只读索引，不碰别的单）。
    /// 库里已有同号的就报错、什么都不改，处理掉重复的再启动。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(26, "业务任务号唯一")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_026 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF OBJECT_ID(N'dbo.rms_tasks', N'U') IS NOT NULL
    AND NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.rms_tasks') AND name = N'IX_rms_tasks_TaskNo' AND is_unique = 1)
BEGIN
    DECLARE @same NVARCHAR(1000) = STUFF((SELECT TOP (20) N',' + ISNULL(CONVERT(NVARCHAR(20), Task_no), N'空') FROM dbo.rms_tasks GROUP BY Task_no HAVING COUNT(*) > 1 FOR XML PATH('')), 1, 1, N'');
    IF @same IS NOT NULL
    BEGIN
        DECLARE @msg NVARCHAR(2000) = N'rms_tasks 有重复的任务号：' + @same + N'。请先核对、处理掉重复的单，再启动';
        THROW 51026, @msg, 1;
    END;

    DECLARE @include NVARCHAR(MAX) = STUFF((SELECT N',' + QUOTENAME(c.name)
        FROM sys.indexes i
        JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE i.object_id = OBJECT_ID(N'dbo.rms_tasks') AND i.name = N'IX_rms_tasks_TaskNo'
        ORDER BY c.column_id FOR XML PATH('')), 1, 1, N'');
    DECLARE @sql NVARCHAR(MAX) = N'CREATE UNIQUE INDEX IX_rms_tasks_TaskNo ON dbo.rms_tasks (Task_no)' + ISNULL(N' INCLUDE (' + @include + N')', N'')
        + CASE WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.rms_tasks') AND name = N'IX_rms_tasks_TaskNo') THEN N' WITH (DROP_EXISTING = ON)' ELSE N'' END;
    EXEC sp_executesql @sql;
END
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_026（业务任务号唯一）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
