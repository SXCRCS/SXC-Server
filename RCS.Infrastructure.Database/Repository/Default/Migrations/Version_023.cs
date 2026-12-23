using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// 内核历史表：作业 kernel_job_his、行走请求 move_request_his、作业状态消息 outbox_msg_his、内核审计 kernel_audit_his。
    /// 列与原表一致，已结束的定时迁入，原表只留没结束的。
    /// 任务号会循环使用，kernel_job_his 的作业号可以重复，用自增列做主键。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(23, "内核历史表")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_023 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
IF OBJECT_ID(N'dbo.kernel_job_his', N'U') IS NULL
    CREATE TABLE dbo.kernel_job_his (
        his_id              BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_kernel_job_his PRIMARY KEY,
        site_id             VARCHAR(32)    NOT NULL,
        job_id              VARCHAR(64)    NOT NULL,
        kind                VARCHAR(16)    NOT NULL,
        status              VARCHAR(32)    NOT NULL,
        active              BIT            NOT NULL,
        priority            INT            NOT NULL,
        order_time_utc      DATETIME2(3)   NOT NULL,
        pickup_layer        INT            NOT NULL,
        pickup_cell_idx     INT            NOT NULL,
        pickup_axes         VARCHAR(16)    NULL,
        dropoff_layer       INT            NOT NULL,
        dropoff_cell_idx    INT            NOT NULL,
        dropoff_axes        VARCHAR(16)    NULL,
        requirement_json    NVARCHAR(MAX)  NOT NULL,
        service_point_key   VARCHAR(128)   NULL,
        port_key            VARCHAR(128)   NULL,
        lane_json           NVARCHAR(400)  NULL,
        charger_code        VARCHAR(64)    NULL,
        abortable           BIT            NOT NULL,
        preconditions_met   BIT            NOT NULL,
        deadline_utc        DATETIME2(3)   NULL,
        job_version         BIGINT         NOT NULL,
        claim_version       BIGINT         NOT NULL,
        segment             INT            NOT NULL,
        claimed_by          INT            NULL,
        request_id          VARCHAR(128)   NULL,
        status_since_utc    DATETIME2(3)   NULL,
        queued_since_utc    DATETIME2(3)   NULL,
        unknown_since_utc   DATETIME2(3)   NULL,
        lost_since_utc      DATETIME2(3)   NULL,
        created_at_utc      DATETIME2(3)   NOT NULL,
        updated_at_utc      DATETIME2(3)   NOT NULL,
        INDEX IX_kernel_job_his_job (site_id, job_id, claim_version),
        INDEX IX_kernel_job_his_updated (site_id, updated_at_utc),
        INDEX IX_kernel_job_his_kind (site_id, kind, updated_at_utc)
    );

IF OBJECT_ID(N'dbo.move_request_his', N'U') IS NULL
    CREATE TABLE dbo.move_request_his (
        site_id                      VARCHAR(32)    NOT NULL,
        request_id                   VARCHAR(128)   NOT NULL,
        job_id                       VARCHAR(64)    NULL,
        claim_version                BIGINT         NULL,
        segment                      INT            NOT NULL,
        rms_id                       INT            NOT NULL,
        purpose                      VARCHAR(32)    NOT NULL,
        abortable                    BIT            NOT NULL,
        goal_layer                   INT            NOT NULL,
        goal_cell_idx                INT            NOT NULL,
        goal_axis                    TINYINT        NULL,
        priority                     INT            NOT NULL,
        order_time_utc               DATETIME2(3)   NOT NULL,
        expected_build_id            BIGINT         NOT NULL,
        expected_config_version      BIGINT         NOT NULL,
        expected_vehicle_generation  BIGINT         NOT NULL,
        remaining_intent_json        NVARCHAR(MAX)  NOT NULL,
        payload_json                 NVARCHAR(MAX)  NOT NULL,
        payload_hash                 BINARY(32)     NOT NULL,
        state                        VARCHAR(32)    NOT NULL,
        reject_reason                NVARCHAR(400)  NULL,
        current_route_id             VARCHAR(64)    NULL,
        submitted_at_utc             DATETIME2(3)   NOT NULL,
        queue_deadline_utc           DATETIME2(3)   NULL,
        version                      BIGINT         NOT NULL,
        updated_at_utc               DATETIME2(3)   NOT NULL,
        outcome                      VARCHAR(32)    NULL,
        cancel_requested             BIT            NOT NULL,
        detail                       NVARCHAR(400)  NULL,
        CONSTRAINT PK_move_request_his PRIMARY KEY (site_id, request_id),
        INDEX IX_move_request_his_job (job_id, claim_version),
        INDEX IX_move_request_his_route (current_route_id)
    );

IF OBJECT_ID(N'dbo.outbox_msg_his', N'U') IS NULL
    CREATE TABLE dbo.outbox_msg_his (
        outbox_id         UNIQUEIDENTIFIER NOT NULL,
        site_id           VARCHAR(32)      NOT NULL,
        aggregate_type    VARCHAR(32)      NOT NULL,
        aggregate_id      VARCHAR(128)     NOT NULL,
        event_type        VARCHAR(32)      NOT NULL,
        payload_json      NVARCHAR(MAX)    NOT NULL,
        seq               BIGINT           NOT NULL,
        created_at_utc    DATETIME2(3)     NOT NULL,
        published_at_utc  DATETIME2(3)     NULL,
        next_retry_utc    DATETIME2(3)     NULL,
        retry_count       INT              NOT NULL,
        version           BIGINT           NOT NULL,
        updated_at_utc    DATETIME2(3)     NOT NULL,
        CONSTRAINT PK_outbox_msg_his PRIMARY KEY NONCLUSTERED (outbox_id),
        INDEX IX_outbox_msg_his_seq CLUSTERED (site_id, seq),
        INDEX IX_outbox_msg_his_aggregate (site_id, aggregate_type, aggregate_id)
    );

IF OBJECT_ID(N'dbo.kernel_audit_his', N'U') IS NULL
    CREATE TABLE dbo.kernel_audit_his (
        audit_id      UNIQUEIDENTIFIER NOT NULL,
        site_id       VARCHAR(32)      NOT NULL,
        operation_id  UNIQUEIDENTIFIER NOT NULL,
        user_op_id    BIGINT           NULL,
        actor         VARCHAR(64)      NOT NULL,
        kind          VARCHAR(32)      NOT NULL,
        before_json   NVARCHAR(MAX)    NOT NULL,
        after_json    NVARCHAR(MAX)    NOT NULL,
        at_utc        DATETIME2(3)     NOT NULL,
        CONSTRAINT PK_kernel_audit_his PRIMARY KEY NONCLUSTERED (audit_id),
        INDEX IX_kernel_audit_his_at CLUSTERED (site_id, at_utc)
    );
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_023（内核历史表）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
