using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 扫码申请历史表 IO_CONTROL_APPLY_HIS：列和 IO_CONTROL_APPLY 一样，每次申请写中间表时同时记一行。
    /// CONTROL_APPLY_ID 照抄申请表的号，不设主键：WMS 清表重新编号后会重复，不能因此挡住扫码申请。
    /// 可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(13, "扫码申请历史表")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_013 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF OBJECT_ID(N'dbo.IO_CONTROL_APPLY_HIS', N'U') IS NULL
    CREATE TABLE dbo.IO_CONTROL_APPLY_HIS (
        CONTROL_APPLY_ID        INT           NOT NULL,
        CONTROL_ID              INT           NULL,
        CONTROL_APPLY_TYPE      VARCHAR(50)   NULL,
        WAREHOUSE_CODE          VARCHAR(50)   NULL,
        DEVICE_CODE             VARCHAR(50)   NULL,
        STOCK_BARCODE           VARCHAR(50)   NULL,
        APPLY_TASK_STATUS       INT           NOT NULL DEFAULT 0,
        CREATE_TIME             VARCHAR(20)   NULL,
        CONTROL_APPLY_PARAMETER NVARCHAR(500) NULL,
        CONTROL_APPLY_PARA01    VARCHAR(50)   NULL,
        CONTROL_APPLY_PARA02    VARCHAR(50)   NULL,
        CONTROL_APPLY_REMARK    NVARCHAR(500) NULL,
        INDEX IX_IO_CONTROL_APPLY_HIS_TIME (CREATE_TIME, CONTROL_APPLY_ID)
    );
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_013（扫码申请历史表）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
