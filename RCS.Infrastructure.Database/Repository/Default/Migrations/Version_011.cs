using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk 2026-12-19：任务归档、报警细化与充电记录。
    /// 1. device_task 加 job_id（所属作业）、started_at_utc（车确认接收、开始执行的时刻），每一段的用时都从这里算；
    /// 2. rms_tasks_his 加 job_id，可以查到这个任务走过的每一段；
    /// 3. vehicle_alarm 加报警时的格码、朝向、车任务号、托盘条码；T_DEVICE_ERROR 加指令、条码、位置、说明；
    /// 4. 新表 vehicle_charge：每次充电一行；
    /// 5. IO_CONTROL_HIS 四个比 IO_CONTROL 窄的列加宽（否则长条码 / 物料名归档会报错，任务完成跟着回滚）；旧数据的时间是 07/15/2026 13:49:50 这种格式，日报和业务留痕解析不了，统一成 2026-07-15 13:49:50；
    /// 6. 旧版本没有记录复位时间，升级前的车辆报警批量确认，之后不会被补上错误的复位时间。
    /// 可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(11, "任务归档、报警细化与充电记录")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_011 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF COL_LENGTH(N'dbo.device_task', N'job_id') IS NULL
    ALTER TABLE dbo.device_task ADD job_id VARCHAR(64) NULL, started_at_utc DATETIME2(3) NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task') AND name = N'IX_device_task_job')
    EXEC (N'CREATE INDEX IX_device_task_job ON dbo.device_task (job_id, rms_id) INCLUDE (created_at_utc, started_at_utc, finished_at_utc, state)');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task') AND name = N'IX_device_task_created')
    EXEC (N'CREATE INDEX IX_device_task_created ON dbo.device_task (created_at_utc)');

IF OBJECT_ID(N'dbo.rms_tasks_his', N'U') IS NOT NULL
BEGIN
    IF COL_LENGTH(N'dbo.rms_tasks_his', N'job_id') IS NULL
        ALTER TABLE dbo.rms_tasks_his ADD job_id VARCHAR(64) NULL;
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.rms_tasks_his') AND name = N'IX_rms_tasks_his_end')
        EXEC (N'CREATE INDEX IX_rms_tasks_his_end ON dbo.rms_tasks_his (end_time)');
END;

IF COL_LENGTH(N'dbo.vehicle_alarm', N'cell_code') IS NULL
    ALTER TABLE dbo.vehicle_alarm ADD cell_code VARCHAR(50) NULL, axis VARCHAR(8) NULL, task_no BIGINT NULL, barcode VARCHAR(50) NULL;
UPDATE dbo.vehicle_alarm SET cleared_at_utc = at_utc WHERE cleared_at_utc IS NULL AND [level] IN ('Info', 'Debug');
UPDATE dbo.vehicle_alarm SET ack_by = 'Version_011', ack_at_utc = SYSUTCDATETIME() WHERE cleared_at_utc IS NULL AND ack_by IS NULL;

IF COL_LENGTH(N'dbo.T_DEVICE_ERROR', N'ERROR_TASK') IS NULL
    ALTER TABLE dbo.T_DEVICE_ERROR ADD ERROR_TASK INT NULL, ERROR_BARCODE VARCHAR(500) NULL, ERROR_LOCATION NVARCHAR(100) NULL, ERROR_REMARK NVARCHAR(300) NULL;

IF OBJECT_ID(N'dbo.vehicle_charge', N'U') IS NULL
    CREATE TABLE dbo.vehicle_charge (
        charge_id    BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_vehicle_charge PRIMARY KEY,
        site_id      VARCHAR(32)  NOT NULL,
        job_id       VARCHAR(64)  NOT NULL,
        rms_id       INT          NOT NULL,
        charger_code VARCHAR(64)  NULL,
        start_utc    DATETIME2(3) NOT NULL,
        end_utc      DATETIME2(3) NULL,
        start_soc    INT          NULL,
        end_soc      INT          NULL,
        INDEX IX_vehicle_charge_start (start_utc, rms_id),
        INDEX IX_vehicle_charge_job (job_id)
    );

IF OBJECT_ID(N'dbo.IO_CONTROL_HIS', N'U') IS NOT NULL
BEGIN
    ALTER TABLE dbo.IO_CONTROL_HIS ALTER COLUMN MANAGE_ID VARCHAR(1000) NULL;
    ALTER TABLE dbo.IO_CONTROL_HIS ALTER COLUMN CONTROL_BATCH VARCHAR(500) NULL;
    ALTER TABLE dbo.IO_CONTROL_HIS ALTER COLUMN DEVICE_CODE VARCHAR(500) NULL;
    ALTER TABLE dbo.IO_CONTROL_HIS ALTER COLUMN MATERIALNAME VARCHAR(500) NULL;
    IF OBJECT_ID(N'dbo.V_IO_CONTROL_HIS', N'V') IS NOT NULL EXEC sp_refreshview N'dbo.V_IO_CONTROL_HIS';
    EXEC (N'UPDATE dbo.IO_CONTROL_HIS
       SET CONTROL_BEGIN_TIME = ISNULL(CONVERT(VARCHAR(19), TRY_CONVERT(DATETIME, CASE WHEN CONTROL_BEGIN_TIME LIKE ''[0-9][0-9]/[0-9][0-9]/[0-9][0-9][0-9][0-9]%'' THEN CONTROL_BEGIN_TIME END, 101), 120), CONTROL_BEGIN_TIME),
           CONTROL_END_TIME   = ISNULL(CONVERT(VARCHAR(19), TRY_CONVERT(DATETIME, CASE WHEN CONTROL_END_TIME   LIKE ''[0-9][0-9]/[0-9][0-9]/[0-9][0-9][0-9][0-9]%'' THEN CONTROL_END_TIME   END, 101), 120), CONTROL_END_TIME)
     WHERE CONTROL_BEGIN_TIME LIKE ''[0-9][0-9]/[0-9][0-9]/[0-9][0-9][0-9][0-9]%''
        OR CONTROL_END_TIME   LIKE ''[0-9][0-9]/[0-9][0-9]/[0-9][0-9][0-9][0-9]%''');
END;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_011（任务归档、报警细化与充电记录）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
