-- shk：【P0-A】移动请求账本索引；每个索引先判断是否存在，脚本可以重复执行
-- shk：按认领查账本行（重启加载"认领没有 fence 的行"、认领关闭时按认领定位）；取代 @001 的唯一索引 UQ_move_request_claim_segment（job_id / claim_version 已改可空）
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'IX_move_request_claim')
    CREATE INDEX IX_move_request_claim ON dbo.move_request (site_id, job_id, claim_version, segment);
-- shk：重启加载按状态筛 Admitted
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'IX_move_request_state')
    CREATE INDEX IX_move_request_state ON dbo.move_request (site_id, state);
