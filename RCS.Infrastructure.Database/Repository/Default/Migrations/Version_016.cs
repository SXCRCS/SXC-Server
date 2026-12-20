using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 设备任务历史表 device_task_his：列与 device_task 一致，已结束的设备任务定时迁入，device_task 只留执行中的。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(16, "设备任务历史表")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_016 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF OBJECT_ID(N'dbo.device_task_his', N'U') IS NULL
    CREATE TABLE dbo.device_task_his (
        task_id               BIGINT         NOT NULL,
        site_id               VARCHAR(32)    NOT NULL,
        rms_id                INT            NOT NULL,
        route_id              VARCHAR(64)    NOT NULL,
        seq                   INT            NOT NULL,
        kind                  VARCHAR(16)    NOT NULL,
        from_step             INT            NOT NULL,
        to_step               INT            NOT NULL,
        from_layer            INT            NOT NULL,
        from_cell_idx         INT            NOT NULL,
        to_layer              INT            NOT NULL,
        to_cell_idx           INT            NOT NULL,
        axis                  TINYINT        NOT NULL,
        state                 VARCHAR(16)    NOT NULL,
        active                BIT            NOT NULL,
        wire_command_id       VARCHAR(128)   NOT NULL,
        command_payload_json  NVARCHAR(MAX)  NOT NULL,
        payload_hash          BINARY(32)     NOT NULL,
        adapter_generation    BIGINT         NOT NULL,
        created_at_utc        DATETIME2(3)   NOT NULL,
        job_id                VARCHAR(64)    NULL,
        started_at_utc        DATETIME2(3)   NULL,
        finished_at_utc       DATETIME2(3)   NULL,
        version               BIGINT         NOT NULL,
        updated_at_utc        DATETIME2(3)   NOT NULL,
        CONSTRAINT PK_device_task_his PRIMARY KEY (task_id)
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task_his') AND name = N'IX_device_task_his_job')
    EXEC (N'CREATE INDEX IX_device_task_his_job ON dbo.device_task_his (job_id, rms_id) INCLUDE (created_at_utc, started_at_utc, finished_at_utc, state)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task_his') AND name = N'IX_device_task_his_created')
    EXEC (N'CREATE INDEX IX_device_task_his_created ON dbo.device_task_his (created_at_utc)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task') AND name = N'IX_device_task_archive')
    EXEC (N'CREATE INDEX IX_device_task_archive ON dbo.device_task (active, updated_at_utc)');
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_016（设备任务历史表）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
