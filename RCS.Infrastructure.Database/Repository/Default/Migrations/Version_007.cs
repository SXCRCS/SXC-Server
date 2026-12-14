using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 业务任务全链路追踪表迁移：
    /// 1. business_flow_trace：留存主单级追溯时间（入库 PLC 扫码申请时间、扫码站台、WMS 下发/接收时间），避免 IO_CONTROL_APPLY 删除后丢失；
    /// 2. business_flow_segment：留存设备分段快照（输送、提升机、四向车虚段的起止时间与关联 job_id），避免 T_DEVICE_TASK / rms_tasks 完成后删除导致历史链路断裂。
    /// 幂等内联 SQL，不改动 WMS 既有表结构；仅支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(7, "业务任务追踪扫码时间与设备分段留痕表")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_007 : Migration
    {
        public override void Up()
        {
            var sqlServer = IfDatabase("SqlServer").Execute;
            sqlServer.Sql(@"
IF OBJECT_ID(N'dbo.business_flow_trace', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.business_flow_trace (
        control_id            INT           NOT NULL,
        task_kind             INT           NULL,
        barcode               NVARCHAR(80)  NULL,
        manage_id             NVARCHAR(100) NULL,
        plc_scan_at_local     DATETIME2(3)  NULL,
        plc_scan_device       NVARCHAR(40)  NULL,
        wms_received_at_local DATETIME2(3)  NULL,
        created_at_utc        DATETIME2(3)  NOT NULL CONSTRAINT DF_business_flow_trace_created DEFAULT SYSUTCDATETIME(),
        updated_at_utc        DATETIME2(3)  NOT NULL CONSTRAINT DF_business_flow_trace_updated DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_business_flow_trace PRIMARY KEY CLUSTERED (control_id)
    );
END;

IF OBJECT_ID(N'dbo.business_flow_segment', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.business_flow_segment (
        control_id       INT          NOT NULL,
        task_id          INT          NOT NULL,
        task_order       INT          NOT NULL,
        task_type        NVARCHAR(32) NOT NULL,
        start_device     NVARCHAR(40) NULL,
        end_device       NVARCHAR(40) NULL,
        task_number      INT          NOT NULL CONSTRAINT DF_business_flow_segment_number DEFAULT 0,
        job_id           NVARCHAR(64) NULL,
        status           NVARCHAR(20) NOT NULL,
        created_at_local DATETIME2(3) NULL,
        started_at_local DATETIME2(3) NULL,
        ended_at_local   DATETIME2(3) NULL,
        updated_at_utc   DATETIME2(3) NOT NULL CONSTRAINT DF_business_flow_segment_updated DEFAULT SYSUTCDATETIME(),
        CONSTRAINT PK_business_flow_segment PRIMARY KEY CLUSTERED (control_id, task_id)
    );
END;

IF NOT EXISTS (
    SELECT 1 FROM sys.indexes
    WHERE name = N'IX_business_flow_segment_control_order'
      AND object_id = OBJECT_ID(N'dbo.business_flow_segment')
)
BEGIN
    CREATE INDEX IX_business_flow_segment_control_order
        ON dbo.business_flow_segment (control_id, task_order, task_id);
END;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_007（业务任务追踪扫码时间与设备分段留痕表）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
