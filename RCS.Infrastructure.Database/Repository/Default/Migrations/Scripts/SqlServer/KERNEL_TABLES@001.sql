-- shk：调度内核线 B 建表：只建线 B 用到的 12 张表 + 2 个序列，列按《数据库设计-表结构-v0.5》（v0.4 全部列 + 内核补列）；
-- shk：每张表 / 序列都先判断是否存在，脚本可以重复执行；只新建，不改不删任何旧表。主键在表内定义，其余索引见 KERNEL_INDEXES@001.sql【迁移方案§2.3.4 / §2.3.8】

-- ==================== 序列 ====================
-- shk：路线号 / 内核请求号持久单调序列（NextRouteSeqAsync），进程重启、记录删净都不回退【v0.4 §3.3】
IF OBJECT_ID(N'dbo.kernel_route_seq', N'SO') IS NULL
    CREATE SEQUENCE dbo.kernel_route_seq AS BIGINT START WITH 1 INCREMENT BY 1 NO CYCLE CACHE 50;

-- shk：设备任务号持久序列（v0.4 §6.2 device_task.task_id）；线 B 仍由适配层给号，序列先建好供线 D 使用
IF OBJECT_ID(N'dbo.device_task_seq', N'SO') IS NULL
    CREATE SEQUENCE dbo.device_task_seq AS BIGINT START WITH 1 INCREMENT BY 1 NO CYCLE CACHE 50;

-- ==================== 内核真源 ====================
-- shk：site_runtime 每场地一行：写权令牌 fencing_token（取写权原子加一，全部内核写事务校验）、运行态、暂停【v0.4 §3.1】
IF OBJECT_ID(N'dbo.site_runtime', N'U') IS NULL
CREATE TABLE dbo.site_runtime (
    site_id               VARCHAR(32)      NOT NULL,
    writer_instance_id    VARCHAR(64)      NOT NULL,
    fencing_token         BIGINT           NOT NULL,
    writer_heartbeat_utc  DATETIME2(3)     NOT NULL,
    paused                BIT              NOT NULL CONSTRAINT DF_site_runtime_paused DEFAULT 0,
    pause_reason          NVARCHAR(500)    NULL,
    pause_op_id           UNIQUEIDENTIFIER NULL,
    run_state             VARCHAR(32)      NOT NULL,
    build_id              BIGINT           NOT NULL CONSTRAINT DF_site_runtime_build DEFAULT 0,
    config_version        BIGINT           NOT NULL CONSTRAINT DF_site_runtime_config DEFAULT 0,
    active_epoch_id       BIGINT           NOT NULL CONSTRAINT DF_site_runtime_epoch DEFAULT 0,
    version               BIGINT           NOT NULL,
    updated_at_utc        DATETIME2(3)     NOT NULL,
    CONSTRAINT PK_site_runtime PRIMARY KEY (site_id)
);

-- shk：tick_epoch 启动审计（只追加；ended_at_utc 事后回填）【v0.4 §3.1】
IF OBJECT_ID(N'dbo.tick_epoch', N'U') IS NULL
CREATE TABLE dbo.tick_epoch (
    epoch_id              BIGINT IDENTITY(1,1) NOT NULL,
    site_id               VARCHAR(32)      NOT NULL,
    writer_instance_id    VARCHAR(64)      NOT NULL,
    fencing_token         BIGINT           NOT NULL,
    startup_utc           DATETIME2(3)     NOT NULL,
    ended_at_utc          DATETIME2(3)     NULL,
    tick_ms               DECIMAL(10,3)    NOT NULL,
    build_id              BIGINT           NOT NULL,
    config_version        BIGINT           NOT NULL,
    note                  NVARCHAR(200)    NULL,
    CONSTRAINT PK_tick_epoch PRIMARY KEY (epoch_id)
);

-- shk：vehicle_runtime 单车整行快照（v0.5：v0.4 全部列 + 状态两维真值 / 载货 / 路线状态记录 / 提交版本与待发命令 / 请求进展 / 请求墓碑补列）；
-- shk：整行单一 version，快照版本 ≤ 库里版本整组忽略【v0.5 §3.2 / 迁移方案§2.3.8】
IF OBJECT_ID(N'dbo.vehicle_runtime', N'U') IS NULL
CREATE TABLE dbo.vehicle_runtime (
    site_id                   VARCHAR(32)      NOT NULL,
    rms_id                    INT              NOT NULL,
    model_id                  VARCHAR(32)      NOT NULL,
    model_version             BIGINT           NOT NULL,
    timing_multiplier         FLOAT            NOT NULL,
    vehicle_state             VARCHAR(32)      NOT NULL,
    state_before_freeze       VARCHAR(32)      NOT NULL,
    vehicle_life              VARCHAR(32)      NULL,
    state_cause               VARCHAR(32)      NULL,
    state_since_utc           DATETIME2(3)     NULL,
    state_detail              NVARCHAR(500)    NULL,
    state_operator            VARCHAR(64)      NULL,
    online_since_utc          DATETIME2(3)     NULL,
    online                    BIT              NOT NULL,
    height_state              TINYINT          NOT NULL CONSTRAINT DF_vehicle_runtime_height DEFAULT 0,
    load_state                TINYINT          NOT NULL CONSTRAINT DF_vehicle_runtime_load DEFAULT 0,
    last_layer                INT              NOT NULL,
    last_cell_idx             INT              NOT NULL,
    last_axis                 TINYINT          NOT NULL,
    last_confirmed_at_utc     DATETIME2(3)     NOT NULL,
    current_route_id          VARCHAR(64)      NULL,
    confirmed_route_id        VARCHAR(64)      NULL,
    granted_route_id          VARCHAR(64)      NULL,
    confirmed_step            INT              NOT NULL,
    granted_step              INT              NOT NULL,
    route_status              VARCHAR(32)      NULL,
    route_state_route_id      VARCHAR(64)      NULL,
    route_state_cause         VARCHAR(32)      NULL,
    route_state_intent        VARCHAR(32)      NULL,
    route_cancel_mode         VARCHAR(32)      NULL,
    route_state_since_utc     DATETIME2(3)     NULL,
    route_state_detail        NVARCHAR(500)    NULL,
    draining                  BIT              NOT NULL,
    cancel_requested          BIT              NOT NULL,
    completion_seen           BIT              NOT NULL,
    dispatch_state            VARCHAR(32)      NOT NULL,
    commit_version            BIGINT           NOT NULL CONSTRAINT DF_vehicle_runtime_commit DEFAULT 0,
    dispatch_command_id       VARCHAR(64)      NULL,
    dispatch_route_id         VARCHAR(64)      NULL,
    dispatch_commit_version   BIGINT           NULL,
    residual_route_id         VARCHAR(64)      NULL,
    residual_confirmed        INT              NULL,
    residual_granted          INT              NULL,
    tail_cells_json           NVARCHAR(MAX)    NOT NULL,
    extra_cells_json          NVARCHAR(MAX)    NOT NULL,
    priority                  INT              NOT NULL,
    order_time_utc            DATETIME2(3)     NULL,
    job_id                    VARCHAR(64)      NULL,
    active_request_id         VARCHAR(128)     NULL,
    claim_version             BIGINT           NULL,
    req_request_id            VARCHAR(128)     NULL,
    req_goal_cell_idx         INT              NULL,
    req_best_distance         INT              NULL,
    req_no_progress           INT              NULL,
    req_recovery_since_utc    DATETIME2(3)     NULL,
    req_exhausted             BIT              NULL,
    last_ended_request_id     VARCHAR(128)     NULL,
    last_ended_outcome        VARCHAR(32)      NULL,
    last_completed_request_id VARCHAR(128)     NULL,
    device_session_id         VARCHAR(64)      NULL,
    last_seq                  BIGINT           NULL,
    last_device_utc           DATETIME2(3)     NULL,
    generation                BIGINT           NOT NULL,
    version                   BIGINT           NOT NULL,
    last_operation_id         UNIQUEIDENTIFIER NOT NULL,
    updated_at_utc            DATETIME2(3)     NOT NULL,
    CONSTRAINT PK_vehicle_runtime PRIMARY KEY (site_id, rms_id)
);

-- shk：route 不可变执行产物（重规划生成新号，不原地改；不存拍窗）【v0.5 §3.3】
IF OBJECT_ID(N'dbo.route', N'U') IS NULL
CREATE TABLE dbo.route (
    site_id                 VARCHAR(32)   NOT NULL,
    route_id                VARCHAR(64)   NOT NULL,
    rms_id                  INT           NOT NULL,
    build_id                BIGINT        NOT NULL,
    config_version          BIGINT        NOT NULL,
    model_id                VARCHAR(32)   NOT NULL,
    model_version           BIGINT        NOT NULL,
    request_id              VARCHAR(128)  NULL,
    job_id                  VARCHAR(64)   NULL,
    claim_version           BIGINT        NULL,
    job_key_version         BIGINT        NULL,
    purpose                 VARCHAR(32)   NOT NULL,
    abortable               BIT           NOT NULL,
    priority                INT           NOT NULL,
    order_time_utc          DATETIME2(3)  NOT NULL,
    first_submitted_at_utc  DATETIME2(3)  NOT NULL,
    last_step               INT           NOT NULL,
    total_duration_seconds  FLOAT         NOT NULL,
    total_cost              FLOAT         NOT NULL,
    original_goal_layer     INT           NOT NULL,
    original_goal_cell_idx  INT           NOT NULL,
    commit_version          BIGINT        NOT NULL CONSTRAINT DF_route_commit DEFAULT 0,
    continuation_id         VARCHAR(64)   NULL,
    payload_hash            BINARY(32)    NOT NULL,
    created_at_utc          DATETIME2(3)  NOT NULL,
    CONSTRAINT PK_route PRIMARY KEY (site_id, route_id)
);

-- shk：route_step 路线逐步内容（步号 = 下标；step=0 动作列全 NULL；占格与资源需求按显式 JSON schema）【v0.5 §3.3】
IF OBJECT_ID(N'dbo.route_step', N'U') IS NULL
CREATE TABLE dbo.route_step (
    site_id              VARCHAR(32)    NOT NULL,
    route_id             VARCHAR(64)    NOT NULL,
    step                 INT            NOT NULL,
    layer                INT            NOT NULL,
    cell_idx             INT            NOT NULL,
    axis                 TINYINT        NOT NULL,
    move_kind            TINYINT        NULL,
    from_axis            TINYINT        NULL,
    to_axis              TINYINT        NULL,
    from_height          TINYINT        NULL,
    to_height            TINYINT        NULL,
    from_load            TINYINT        NULL,
    to_load              TINYINT        NULL,
    stop_at_end          BIT            NOT NULL,
    legal_stop           BIT            NOT NULL,
    footprint_json       NVARCHAR(MAX)  NOT NULL,
    resource_needs_json  NVARCHAR(MAX)  NOT NULL,
    CONSTRAINT PK_route_step PRIMARY KEY (site_id, route_id, step)
);

-- shk：vehicle_intent 每车 Pending / Continuation 各一个 Active 槽（v0.5 补列：定序键版本、用途、定时重试、待人工、续程链号、资格时刻、接受时刻）【v0.5 §3.4】
IF OBJECT_ID(N'dbo.vehicle_intent', N'U') IS NULL
CREATE TABLE dbo.vehicle_intent (
    intent_id           UNIQUEIDENTIFIER NOT NULL,
    site_id             VARCHAR(32)      NOT NULL,
    rms_id              INT              NOT NULL,
    intent_kind         VARCHAR(16)      NOT NULL,
    state               VARCHAR(16)      NOT NULL,
    goal_layer          INT              NOT NULL,
    goal_cell_idx       INT              NOT NULL,
    goal_axis           TINYINT          NULL,
    priority            INT              NOT NULL,
    order_time_utc      DATETIME2(3)     NOT NULL,
    job_id              VARCHAR(64)      NULL,
    request_id          VARCHAR(128)     NULL,
    claim_version       BIGINT           NULL,
    job_key_version     BIGINT           NOT NULL CONSTRAINT DF_vehicle_intent_keyver DEFAULT 1,
    temp_route_id       VARCHAR(64)      NULL,
    reason              VARCHAR(64)      NULL,
    purpose             VARCHAR(32)      NULL,
    timer_retries       INT              NOT NULL CONSTRAINT DF_vehicle_intent_retries DEFAULT 0,
    manual_required     BIT              NOT NULL CONSTRAINT DF_vehicle_intent_manual DEFAULT 0,
    continuation_id     VARCHAR(64)      NULL,
    eligible_since_utc  DATETIME2(3)     NULL,
    accepted_at_utc     DATETIME2(3)     NULL,
    submitted_at_utc    DATETIME2(3)     NOT NULL,
    queue_deadline_utc  DATETIME2(3)     NULL,
    version             BIGINT           NOT NULL,
    updated_at_utc      DATETIME2(3)     NOT NULL,
    CONSTRAINT PK_vehicle_intent PRIMARY KEY (intent_id)
);

-- shk：lease 资源持有与人工隔离（Released 是幂等墓碑；v0.5 补 route_id / step 持有原因）【v0.5 §3.5】
IF OBJECT_ID(N'dbo.lease', N'U') IS NULL
CREATE TABLE dbo.lease (
    lease_id         UNIQUEIDENTIFIER NOT NULL,
    site_id          VARCHAR(32)      NOT NULL,
    build_id         BIGINT           NOT NULL,
    layer            INT              NOT NULL,
    resource_kind    TINYINT          NOT NULL,
    resource_id      INT              NOT NULL,
    owner_rms        INT              NOT NULL,
    direction_mask   TINYINT          NOT NULL,
    status           TINYINT          NOT NULL,
    acquired_at_utc  DATETIME2(3)     NOT NULL,
    released_at_utc  DATETIME2(3)     NULL,
    reason           NVARCHAR(500)    NOT NULL,
    release_reason   NVARCHAR(500)    NULL,
    release_op_id    UNIQUEIDENTIFIER NULL,
    route_id         VARCHAR(64)      NULL,
    step             INT              NOT NULL CONSTRAINT DF_lease_step DEFAULT -1,
    version          BIGINT           NOT NULL,
    updated_at_utc   DATETIME2(3)     NOT NULL,
    CONSTRAINT PK_lease PRIMARY KEY (lease_id)
);

-- shk：move_request 自动业务请求登记（线 B 只建表，线 E 业务接入时写）【v0.4 §4.3】
IF OBJECT_ID(N'dbo.move_request', N'U') IS NULL
CREATE TABLE dbo.move_request (
    site_id                      VARCHAR(32)   NOT NULL,
    request_id                   VARCHAR(128)  NOT NULL,
    job_id                       VARCHAR(64)   NOT NULL,
    claim_version                BIGINT        NOT NULL,
    segment                      INT           NOT NULL,
    rms_id                       INT           NOT NULL,
    purpose                      VARCHAR(32)   NOT NULL,
    abortable                    BIT           NOT NULL,
    goal_layer                   INT           NOT NULL,
    goal_cell_idx                INT           NOT NULL,
    goal_axis                    TINYINT       NULL,
    priority                     INT           NOT NULL,
    order_time_utc               DATETIME2(3)  NOT NULL,
    expected_build_id            BIGINT        NOT NULL,
    expected_config_version      BIGINT        NOT NULL,
    expected_vehicle_generation  BIGINT        NOT NULL,
    remaining_intent_json        NVARCHAR(MAX) NOT NULL,
    payload_json                 NVARCHAR(MAX) NOT NULL,
    payload_hash                 BINARY(32)    NOT NULL,
    state                        VARCHAR(32)   NOT NULL,
    reject_reason                VARCHAR(64)   NULL,
    current_route_id             VARCHAR(64)   NULL,
    submitted_at_utc             DATETIME2(3)  NOT NULL,
    queue_deadline_utc           DATETIME2(3)  NULL,
    version                      BIGINT        NOT NULL,
    updated_at_utc               DATETIME2(3)  NOT NULL,
    CONSTRAINT PK_move_request PRIMARY KEY (site_id, request_id)
);

-- shk：kernel_operation 安全写操作回执（与事实同事务写；同号异内容拒绝）【v0.4 §3.7】
IF OBJECT_ID(N'dbo.kernel_operation', N'U') IS NULL
CREATE TABLE dbo.kernel_operation (
    site_id            VARCHAR(32)      NOT NULL,
    operation_id       UNIQUEIDENTIFIER NOT NULL,
    operation_kind     VARCHAR(32)      NOT NULL,
    rms_id             INT              NULL,
    request_id         VARCHAR(128)     NULL,
    payload_hash       BINARY(32)       NOT NULL,
    result_json        NVARCHAR(MAX)    NOT NULL,
    committed_version  BIGINT           NULL,
    at_utc             DATETIME2(3)     NOT NULL,
    CONSTRAINT PK_kernel_operation PRIMARY KEY (site_id, operation_id)
);

-- shk：kernel_audit 内核审计（只追加）【v0.4 §3.7】
IF OBJECT_ID(N'dbo.kernel_audit', N'U') IS NULL
CREATE TABLE dbo.kernel_audit (
    audit_id      UNIQUEIDENTIFIER NOT NULL,
    site_id       VARCHAR(32)      NOT NULL,
    operation_id  UNIQUEIDENTIFIER NOT NULL,
    user_op_id    BIGINT           NULL,
    actor         VARCHAR(64)      NOT NULL,
    kind          VARCHAR(32)      NOT NULL,
    before_json   NVARCHAR(MAX)    NOT NULL,
    after_json    NVARCHAR(MAX)    NOT NULL,
    at_utc        DATETIME2(3)     NOT NULL,
    CONSTRAINT PK_kernel_audit PRIMARY KEY (audit_id)
);

-- shk：vehicle_alarm 告警投影（ack / cleared 事后更新，补 version / updated_at_utc）【v0.4 §5】
IF OBJECT_ID(N'dbo.vehicle_alarm', N'U') IS NULL
CREATE TABLE dbo.vehicle_alarm (
    alarm_id        UNIQUEIDENTIFIER NOT NULL,
    site_id         VARCHAR(32)      NOT NULL,
    rms_id          INT              NULL,
    level           VARCHAR(32)      NOT NULL,
    kind            VARCHAR(32)      NOT NULL,
    message         NVARCHAR(500)    NOT NULL,
    layer           INT              NULL,
    cell_idx        INT              NULL,
    route_id        VARCHAR(64)      NULL,
    at_utc          DATETIME2(3)     NOT NULL,
    ack_by          VARCHAR(64)      NULL,
    ack_at_utc      DATETIME2(3)     NULL,
    cleared_at_utc  DATETIME2(3)     NULL,
    version         BIGINT           NOT NULL CONSTRAINT DF_vehicle_alarm_version DEFAULT 1,
    updated_at_utc  DATETIME2(3)     NOT NULL,
    CONSTRAINT PK_vehicle_alarm PRIMARY KEY (alarm_id)
);

-- shk：device_task 适配层设备任务（同车最多一条 active；先落库后下发）【v0.4 §6.2】
IF OBJECT_ID(N'dbo.device_task', N'U') IS NULL
CREATE TABLE dbo.device_task (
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
    finished_at_utc       DATETIME2(3)   NULL,
    version               BIGINT         NOT NULL,
    updated_at_utc        DATETIME2(3)   NOT NULL,
    CONSTRAINT PK_device_task PRIMARY KEY (task_id)
);
