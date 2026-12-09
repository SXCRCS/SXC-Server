-- shk：调度内核线 E 建表：作业库真源 kernel_job（2026-12-08 用户选定，取代 rms_tasks 扩展列 + job_claim）、outbox_msg、vehicle_occupancy、wcs_user_op，
-- shk：以及 rms_tasks.job_id（E-3 桥接关联业务任务）。每张表 / 每个补列先判断是否存在，脚本可以重复执行；只新建 / 加可空列，不改不删旧表【迁移方案§2.3.12 E-2】

-- ==================== 旧表补列 ====================
-- shk：业务任务对应的内核作业号（E-3 桥接入池时回写；空 = 未入内核）
IF COL_LENGTH(N'dbo.rms_tasks', N'job_id') IS NULL
    ALTER TABLE dbo.rms_tasks ADD job_id VARCHAR(64) NULL;

-- ==================== 作业库（v0.5 §4 的内核落地版） ====================
-- shk：kernel_job 一个作业一行：定义（种类、取放位姿、要求、服务点 / 口 / 巷道 / 充电位）+ 状态（状态、版本、认领版本、分段、认领车、请求号、计时）。
-- shk：格存 (层, 本层格号)；计时存 UTC（内核拍号原点每次启动重置，不能落库）；active = 活动认领（非 New / Completed / Cancelled）
IF OBJECT_ID(N'dbo.kernel_job', N'U') IS NULL
CREATE TABLE dbo.kernel_job (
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
    CONSTRAINT PK_kernel_job PRIMARY KEY (site_id, job_id)
);

-- ==================== WCS 可靠性（v0.5 §7） ====================
-- shk：outbox_msg 业务事件出箱（作业认领 / 迁移 / 释放 / 完成 / 死锁中止）：与作业状态同事务写，E-3 桥接消费后置 published_at_utc
IF OBJECT_ID(N'dbo.outbox_msg', N'U') IS NULL
CREATE TABLE dbo.outbox_msg (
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
    CONSTRAINT PK_outbox_msg PRIMARY KEY (outbox_id)
);

-- shk：wcs_user_op 人工操作授权 / 请求记录（E-4 人工命令写；执行结果看 kernel_audit）
IF OBJECT_ID(N'dbo.wcs_user_op', N'U') IS NULL
CREATE TABLE dbo.wcs_user_op (
    op_id                BIGINT IDENTITY(1,1) NOT NULL,
    site_id              VARCHAR(32)      NOT NULL,
    operation_id         UNIQUEIDENTIFIER NOT NULL,
    op_type              VARCHAR(32)      NOT NULL,
    target_type          VARCHAR(16)      NOT NULL,
    target_id            VARCHAR(128)     NOT NULL,
    operator_id          VARCHAR(64)      NOT NULL,
    reason               NVARCHAR(500)    NOT NULL,
    evidence_json        NVARCHAR(MAX)    NOT NULL,
    authorization_state  VARCHAR(16)      NOT NULL,
    requested_at_utc     DATETIME2(3)     NOT NULL,
    version              BIGINT           NOT NULL,
    updated_at_utc       DATETIME2(3)     NOT NULL,
    CONSTRAINT PK_wcs_user_op PRIMARY KEY (op_id)
);

-- ==================== 只读投影（v0.5 §5） ====================
-- shk：vehicle_occupancy 占用投影（E-4 写；派生、可能落后一个批次，不作许可 / 恢复真源；同格可有多个来源）
IF OBJECT_ID(N'dbo.vehicle_occupancy', N'U') IS NULL
CREATE TABLE dbo.vehicle_occupancy (
    site_id           VARCHAR(32)   NOT NULL,
    build_id          BIGINT        NOT NULL,
    layer             INT           NOT NULL,
    cell_idx          INT           NOT NULL,
    owner_rms         INT           NOT NULL,
    source            VARCHAR(16)   NOT NULL,
    source_ref        VARCHAR(128)  NOT NULL,
    source_version    BIGINT        NOT NULL,
    projected_at_utc  DATETIME2(3)  NOT NULL,
    CONSTRAINT PK_vehicle_occupancy PRIMARY KEY (site_id, layer, cell_idx, owner_rms, source, source_ref)
);
