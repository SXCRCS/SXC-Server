-- shk：调度内核线 E 索引；每个索引先判断是否存在，脚本可以重复执行【迁移方案§2.3.12 E-2】
-- shk：每车唯一活动认领（取代 job_claim 的 UQ(site_id, rms_id) WHERE active = 1）：作业库内存检查之外的库级兜底
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.kernel_job') AND name = N'UQ_kernel_job_active_rms')
    CREATE UNIQUE INDEX UQ_kernel_job_active_rms ON dbo.kernel_job (site_id, claimed_by) WHERE active = 1 AND claimed_by IS NOT NULL;
-- shk：服务点互斥：同一服务点同时只有一个活动作业
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.kernel_job') AND name = N'UQ_kernel_job_active_service_point')
    CREATE UNIQUE INDEX UQ_kernel_job_active_service_point ON dbo.kernel_job (site_id, service_point_key) WHERE active = 1 AND service_point_key IS NOT NULL;
-- shk：启动加载未结束作业
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.kernel_job') AND name = N'IX_kernel_job_status')
    CREATE INDEX IX_kernel_job_status ON dbo.kernel_job (site_id, status);
-- shk：出箱待发布扫描
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.outbox_msg') AND name = N'IX_outbox_msg_pending')
    CREATE INDEX IX_outbox_msg_pending ON dbo.outbox_msg (site_id, published_at_utc, next_retry_utc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.outbox_msg') AND name = N'IX_outbox_msg_aggregate')
    CREATE INDEX IX_outbox_msg_aggregate ON dbo.outbox_msg (site_id, aggregate_type, aggregate_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.wcs_user_op') AND name = N'UQ_wcs_user_op_operation')
    CREATE UNIQUE INDEX UQ_wcs_user_op_operation ON dbo.wcs_user_op (site_id, operation_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_occupancy') AND name = N'IX_vehicle_occupancy_cell')
    CREATE INDEX IX_vehicle_occupancy_cell ON dbo.vehicle_occupancy (site_id, layer, cell_idx);
-- shk：桥接按作业号反查业务任务
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.rms_tasks') AND name = N'IX_rms_tasks_job_id')
    CREATE INDEX IX_rms_tasks_job_id ON dbo.rms_tasks (job_id) WHERE job_id IS NOT NULL;
