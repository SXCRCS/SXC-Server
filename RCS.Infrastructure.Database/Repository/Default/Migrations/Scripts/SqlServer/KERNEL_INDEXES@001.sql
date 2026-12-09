-- shk：调度内核线 B 索引：v0.4 / v0.5 的唯一索引、筛选唯一索引、普通索引（主键已在 KERNEL_TABLES@001.sql 表内定义）；
-- shk：每个索引先判断是否存在，脚本可以重复执行【迁移方案§2.3.4 / v0.5 §3】

-- tick_epoch
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.tick_epoch') AND name = N'IX_tick_epoch_site_startup')
    CREATE INDEX IX_tick_epoch_site_startup ON dbo.tick_epoch (site_id, startup_utc);

-- vehicle_runtime
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_runtime') AND name = N'IX_vehicle_runtime_current_route')
    CREATE INDEX IX_vehicle_runtime_current_route ON dbo.vehicle_runtime (site_id, current_route_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_runtime') AND name = N'IX_vehicle_runtime_residual_route')
    CREATE INDEX IX_vehicle_runtime_residual_route ON dbo.vehicle_runtime (site_id, residual_route_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_runtime') AND name = N'IX_vehicle_runtime_state')
    CREATE INDEX IX_vehicle_runtime_state ON dbo.vehicle_runtime (site_id, vehicle_state);

-- route / route_step
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.route') AND name = N'IX_route_rms')
    CREATE INDEX IX_route_rms ON dbo.route (site_id, rms_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.route') AND name = N'IX_route_request')
    CREATE INDEX IX_route_request ON dbo.route (site_id, request_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.route_step') AND name = N'IX_route_step_cell')
    CREATE INDEX IX_route_step_cell ON dbo.route_step (site_id, layer, cell_idx);

-- vehicle_intent：每车每种类只有一个 Active 槽
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_intent') AND name = N'UQ_vehicle_intent_active')
    CREATE UNIQUE INDEX UQ_vehicle_intent_active ON dbo.vehicle_intent (site_id, rms_id, intent_kind) WHERE state = 'Active';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_intent') AND name = N'IX_vehicle_intent_order')
    CREATE INDEX IX_vehicle_intent_order ON dbo.vehicle_intent (site_id, state, priority DESC, order_time_utc, rms_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_intent') AND name = N'IX_vehicle_intent_request')
    CREATE INDEX IX_vehicle_intent_request ON dbo.vehicle_intent (site_id, request_id);

-- lease：Cell 只用于人工隔离（同格最多一条 Quarantined）；同一持有者对同一资源最多一条 Held；索引不含 epoch / build，防止新纪元绕过约束
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.lease') AND name = N'UQ_lease_cell_quarantine')
    CREATE UNIQUE INDEX UQ_lease_cell_quarantine ON dbo.lease (site_id, layer, resource_id) WHERE resource_kind = 0 AND status = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.lease') AND name = N'UQ_lease_held_owner')
    CREATE UNIQUE INDEX UQ_lease_held_owner ON dbo.lease (site_id, layer, resource_kind, resource_id, owner_rms) WHERE status = 0;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.lease') AND name = N'IX_lease_status')
    CREATE INDEX IX_lease_status ON dbo.lease (site_id, status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.lease') AND name = N'IX_lease_owner_status')
    CREATE INDEX IX_lease_owner_status ON dbo.lease (site_id, owner_rms, status);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.lease') AND name = N'IX_lease_resource_status')
    CREATE INDEX IX_lease_resource_status ON dbo.lease (site_id, layer, resource_kind, resource_id, status);

-- move_request
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'UQ_move_request_claim_segment')
    CREATE UNIQUE INDEX UQ_move_request_claim_segment ON dbo.move_request (site_id, job_id, claim_version, segment);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'IX_move_request_rms_state')
    CREATE INDEX IX_move_request_rms_state ON dbo.move_request (site_id, rms_id, state);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.move_request') AND name = N'IX_move_request_route')
    CREATE INDEX IX_move_request_route ON dbo.move_request (site_id, current_route_id);

-- kernel_audit
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.kernel_audit') AND name = N'UQ_kernel_audit_op_kind')
    CREATE UNIQUE INDEX UQ_kernel_audit_op_kind ON dbo.kernel_audit (site_id, operation_id, kind);

-- vehicle_alarm
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_alarm') AND name = N'IX_vehicle_alarm_rms_at')
    CREATE INDEX IX_vehicle_alarm_rms_at ON dbo.vehicle_alarm (site_id, rms_id, at_utc);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.vehicle_alarm') AND name = N'IX_vehicle_alarm_level_cleared')
    CREATE INDEX IX_vehicle_alarm_level_cleared ON dbo.vehicle_alarm (site_id, level, cleared_at_utc);

-- device_task：同车最多一条 active
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task') AND name = N'UQ_device_task_route_seq')
    CREATE UNIQUE INDEX UQ_device_task_route_seq ON dbo.device_task (site_id, route_id, seq);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task') AND name = N'UQ_device_task_wire_command')
    CREATE UNIQUE INDEX UQ_device_task_wire_command ON dbo.device_task (site_id, wire_command_id);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task') AND name = N'UQ_device_task_active')
    CREATE UNIQUE INDEX UQ_device_task_active ON dbo.device_task (site_id, rms_id) WHERE active = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.device_task') AND name = N'IX_device_task_rms_state')
    CREATE INDEX IX_device_task_rms_state ON dbo.device_task (site_id, rms_id, state);
