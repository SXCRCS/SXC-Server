-- shk：【P0-A】移动请求账本 + 认领关闭 fence 持久化：新建 claim_fence，改造线 B 只建未用的 move_request（该表无数据）。
-- shk：每一步先判断是否已做过，脚本可以重复执行

-- ==================== 认领关闭 fence ====================
-- shk：【P0-A】认领关闭后到达的该认领版本的任何段一律拒绝；只增不删，重启后整表读回
IF OBJECT_ID(N'dbo.claim_fence', N'U') IS NULL
CREATE TABLE dbo.claim_fence (
    site_id         VARCHAR(32)   NOT NULL,
    job_id          VARCHAR(64)   NOT NULL,
    claim_version   BIGINT        NOT NULL,
    closed_at_utc   DATETIME2(3)  NOT NULL,
    CONSTRAINT PK_claim_fence PRIMARY KEY (site_id, job_id, claim_version)
);

-- ==================== move_request 改造 ====================
-- shk：【P0-A】原唯一索引含 job_id / claim_version，改可空前先删（KERNEL_INDEXES@004 重建为普通索引：无认领的请求这两列为空，且同一段允许换请求号重发）
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'UQ_move_request_claim_segment')
    DROP INDEX UQ_move_request_claim_segment ON dbo.move_request;

-- shk：【P0-A】job_id / claim_version 改可空（人工 / 避让等无认领的请求）
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'job_id' AND is_nullable = 0)
    ALTER TABLE dbo.move_request ALTER COLUMN job_id VARCHAR(64) NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'claim_version' AND is_nullable = 0)
    ALTER TABLE dbo.move_request ALTER COLUMN claim_version BIGINT NULL;

-- shk：【P0-A】reject_reason 加宽为 NVARCHAR(400)（nvarchar 的 max_length 按字节 = 800）
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'reject_reason' AND (system_type_id <> 231 OR max_length <> 800))
    ALTER TABLE dbo.move_request ALTER COLUMN reject_reason NVARCHAR(400) NULL;

-- shk：【P0-A】新增列：结局、已请求取消、结局说明
IF COL_LENGTH(N'dbo.move_request', N'outcome') IS NULL
    ALTER TABLE dbo.move_request ADD outcome VARCHAR(32) NULL;
IF COL_LENGTH(N'dbo.move_request', N'cancel_requested') IS NULL
    ALTER TABLE dbo.move_request ADD cancel_requested BIT NOT NULL CONSTRAINT DF_move_request_cancel_requested DEFAULT 0;
IF COL_LENGTH(N'dbo.move_request', N'detail') IS NULL
    ALTER TABLE dbo.move_request ADD detail NVARCHAR(400) NULL;
