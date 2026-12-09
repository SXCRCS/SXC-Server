-- shk：调度内核线 C 建表：v0.4 §3.6 静态定义（按 build_id 发布的不可变地图与资源定义）+ 多层补列；
-- shk：每张表 / 每个补列先判断是否存在，脚本可以重复执行；只新建 / 加可空列，不改不删旧表【迁移方案§2.3.9 / §2.3.10】

-- ==================== 多层补列（v0.5） ====================
-- shk：请求进展记账的原目标所在层（多层下目标格存本层格号）
IF COL_LENGTH(N'dbo.vehicle_runtime', N'req_goal_layer') IS NULL
    ALTER TABLE dbo.vehicle_runtime ADD req_goal_layer INT NULL;
-- shk：动作固定耗时（秒）：提升机换层 = 固定 + 层差 × 每层秒数
IF COL_LENGTH(N'dbo.route_step', N'fixed_sec') IS NULL
    ALTER TABLE dbo.route_step ADD fixed_sec FLOAT NULL;

-- ==================== 静态定义（v0.4 §3.6，发布） ====================
-- shk：site_config 每次发布一行（不可变）：地图几何、拍长、内核 / 避让参数；v0.5 扩展：层号列表、内容哈希、场地规则（字典归属、提升机、避让点、安全区、阈值）
IF OBJECT_ID(N'dbo.site_config', N'U') IS NULL
CREATE TABLE dbo.site_config (
    site_id              VARCHAR(32)    NOT NULL,
    config_version       BIGINT         NOT NULL,
    build_id             BIGINT         NOT NULL,
    schema_version       INT            NOT NULL,
    width                INT            NOT NULL,
    height               INT            NOT NULL,
    tick_ms              DECIMAL(10,3)  NOT NULL,
    kernel_params_json   NVARCHAR(MAX)  NOT NULL,
    evasion_params_json  NVARCHAR(MAX)  NOT NULL,
    layers_json          NVARCHAR(MAX)  NOT NULL,
    site_rules_json      NVARCHAR(MAX)  NOT NULL,
    content_hash         BINARY(32)     NOT NULL,
    published_at_utc     DATETIME2(3)   NOT NULL,
    created_by           VARCHAR(64)    NOT NULL,
    CONSTRAINT PK_site_config PRIMARY KEY (site_id, config_version)
);

-- shk：cell 按 build_id 发布的地图格（cell_idx = 本层格号 = y × width + x）；v0.5 扩展载货规则两列
IF OBJECT_ID(N'dbo.cell', N'U') IS NULL
CREATE TABLE dbo.cell (
    site_id          VARCHAR(32)  NOT NULL,
    build_id         BIGINT       NOT NULL,
    layer            INT          NOT NULL,
    cell_idx         INT          NOT NULL,
    x                INT          NOT NULL,
    y                INT          NOT NULL,
    cell_code        VARCHAR(32)  NOT NULL,
    cell_type        TINYINT      NOT NULL,
    default_axis     TINYINT      NULL,
    scarcity_weight  FLOAT        NOT NULL,
    no_stop          BIT          NOT NULL,
    key_cell         BIT          NOT NULL,
    group_code       VARCHAR(32)  NULL,
    loaded_no_entry  BIT          NOT NULL CONSTRAINT DF_cell_loaded_no_entry DEFAULT 0,
    loaded_no_stop   BIT          NOT NULL CONSTRAINT DF_cell_loaded_no_stop DEFAULT 0,
    CONSTRAINT PK_cell PRIMARY KEY (site_id, build_id, layer, cell_idx)
);

-- shk：lane 巷道（方向锁 / 尽头独占）
IF OBJECT_ID(N'dbo.lane', N'U') IS NULL
CREATE TABLE dbo.lane (
    site_id             VARCHAR(32)  NOT NULL,
    build_id            BIGINT       NOT NULL,
    layer               INT          NOT NULL,
    lane_id             INT          NOT NULL,
    axis                TINYINT      NOT NULL,
    allowed_directions  TINYINT      NOT NULL,
    dead_end            BIT          NOT NULL,
    CONSTRAINT PK_lane PRIMARY KEY (site_id, build_id, layer, lane_id)
);

IF OBJECT_ID(N'dbo.lane_cell', N'U') IS NULL
CREATE TABLE dbo.lane_cell (
    site_id   VARCHAR(32)  NOT NULL,
    build_id  BIGINT       NOT NULL,
    layer     INT          NOT NULL,
    lane_id   INT          NOT NULL,
    seq       INT          NOT NULL,
    cell_idx  INT          NOT NULL,
    CONSTRAINT PK_lane_cell PRIMARY KEY (site_id, build_id, layer, lane_id, seq)
);

-- shk：zone 区域限额（线 C 暂无区域规则，表先建）
IF OBJECT_ID(N'dbo.zone', N'U') IS NULL
CREATE TABLE dbo.zone (
    site_id   VARCHAR(32)   NOT NULL,
    build_id  BIGINT        NOT NULL,
    layer     INT           NOT NULL,
    zone_id   INT           NOT NULL,
    capacity  INT           NOT NULL CONSTRAINT CK_zone_capacity CHECK (capacity > 0),
    name      NVARCHAR(64)  NOT NULL,
    CONSTRAINT PK_zone PRIMARY KEY (site_id, build_id, layer, zone_id)
);

IF OBJECT_ID(N'dbo.zone_cell', N'U') IS NULL
CREATE TABLE dbo.zone_cell (
    site_id   VARCHAR(32)  NOT NULL,
    build_id  BIGINT       NOT NULL,
    layer     INT          NOT NULL,
    zone_id   INT          NOT NULL,
    cell_idx  INT          NOT NULL,
    CONSTRAINT PK_zone_cell PRIMARY KEY (site_id, build_id, layer, zone_id, cell_idx)
);

-- shk：resource_definition 资源定义（提升机 / 充电位 / 巷道等）；跨层提升机 layer = -1，成员格在 cells_json 里逐格带层；
-- shk：v0.5 扩展 params_json（提升机：每层秒数、固定耗时、能否载载货车）
IF OBJECT_ID(N'dbo.resource_definition', N'U') IS NULL
CREATE TABLE dbo.resource_definition (
    site_id        VARCHAR(32)    NOT NULL,
    build_id       BIGINT         NOT NULL,
    layer          INT            NOT NULL,
    resource_id    INT            NOT NULL,
    resource_kind  TINYINT        NOT NULL,
    name           NVARCHAR(64)   NOT NULL,
    policy         VARCHAR(32)    NOT NULL,
    capacity       INT            NOT NULL,
    cells_json     NVARCHAR(MAX)  NOT NULL,
    params_json    NVARCHAR(MAX)  NULL,
    CONSTRAINT PK_resource_definition PRIMARY KEY (site_id, build_id, layer, resource_kind, resource_id)
);
