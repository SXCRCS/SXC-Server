-- shk：调度内核线 B 表 / 列说明（同主程序脚本的 MS_Description 写法）；存在则更新、不存在则添加，脚本可以重复执行【迁移方案§2.3.4】
DECLARE @d TABLE (t SYSNAME NOT NULL, c SYSNAME NULL, v NVARCHAR(400) NOT NULL);
INSERT INTO @d (t, c, v) VALUES
-- site_runtime
(N'site_runtime', NULL, N'调度内核场地运行态（每场地一行，写权令牌）'),
(N'site_runtime', N'site_id', N'场地'),
(N'site_runtime', N'writer_instance_id', N'当前写权实例'),
(N'site_runtime', N'fencing_token', N'写权令牌：取写权原子加一，内核写事务都校验'),
(N'site_runtime', N'writer_heartbeat_utc', N'写权心跳（UTC，只用于交接与告警）'),
(N'site_runtime', N'paused', N'人工暂停（跨重启保留）'),
(N'site_runtime', N'pause_reason', N'暂停原因'),
(N'site_runtime', N'pause_op_id', N'暂停操作号'),
(N'site_runtime', N'run_state', N'运行态 Recovering/Running/Paused'),
(N'site_runtime', N'build_id', N'当前地图版本（线 C 前为 0）'),
(N'site_runtime', N'config_version', N'当前配置版本（线 C 前为 0）'),
(N'site_runtime', N'active_epoch_id', N'当前启动纪元（只作审计关联）'),
(N'site_runtime', N'version', N'并发版本'),
(N'site_runtime', N'updated_at_utc', N'更新时间（UTC）'),
-- tick_epoch
(N'tick_epoch', NULL, N'调度内核启动审计（只追加）'),
(N'tick_epoch', N'epoch_id', N'自增主键'),
(N'tick_epoch', N'fencing_token', N'本次启动取得的写权令牌'),
(N'tick_epoch', N'startup_utc', N'启动时间（UTC）'),
(N'tick_epoch', N'ended_at_utc', N'结束时间（UTC，事后回填）'),
(N'tick_epoch', N'tick_ms', N'拍长（毫秒，配置值，不是拍号）'),
-- vehicle_runtime
(N'vehicle_runtime', NULL, N'调度内核单车整行快照（单一版本，v0.5）'),
(N'vehicle_runtime', N'rms_id', N'车号'),
(N'vehicle_runtime', N'model_id', N'车型'),
(N'vehicle_runtime', N'model_version', N'车型安全几何解释版本'),
(N'vehicle_runtime', N'timing_multiplier', N'耗时倍率'),
(N'vehicle_runtime', N'vehicle_state', N'对外状态投影'),
(N'vehicle_runtime', N'state_before_freeze', N'冻结前对外状态（只供展示）'),
(N'vehicle_runtime', N'vehicle_life', N'生命周期真值 Locating/Schedulable/Fault/Maintenance（NULL=旧数据无状态写组）'),
(N'vehicle_runtime', N'state_cause', N'生命周期进入原因'),
(N'vehicle_runtime', N'state_since_utc', N'生命周期进入时刻（UTC）'),
(N'vehicle_runtime', N'state_detail', N'生命周期说明'),
(N'vehicle_runtime', N'state_operator', N'人工迁移操作人'),
(N'vehicle_runtime', N'online_since_utc', N'在线性最近变化时刻（UTC）'),
(N'vehicle_runtime', N'online', N'在线'),
(N'vehicle_runtime', N'height_state', N'顶升高度 0=Low/1=Mid/2=High'),
(N'vehicle_runtime', N'load_state', N'载货 0=Empty/1=Loaded'),
(N'vehicle_runtime', N'last_layer', N'最后确认位姿：层'),
(N'vehicle_runtime', N'last_cell_idx', N'最后确认位姿：格'),
(N'vehicle_runtime', N'last_axis', N'最后确认位姿：轴 0=Main/1=Cross'),
(N'vehicle_runtime', N'last_confirmed_at_utc', N'最后确认时刻（UTC）'),
(N'vehicle_runtime', N'current_route_id', N'当前路线'),
(N'vehicle_runtime', N'confirmed_route_id', N'已确认步所属路线'),
(N'vehicle_runtime', N'granted_route_id', N'已许可步所属路线'),
(N'vehicle_runtime', N'confirmed_step', N'已确认步（无路线 -1）'),
(N'vehicle_runtime', N'granted_step', N'已许可步（无路线 -1）'),
(N'vehicle_runtime', N'route_status', N'当前路线状态；无路线时为最近一条路线的终态'),
(N'vehicle_runtime', N'route_state_route_id', N'路线状态记录所属路线'),
(N'vehicle_runtime', N'route_state_cause', N'路线状态进入原因'),
(N'vehicle_runtime', N'route_state_intent', N'收尾意图（收尾中将以哪个终态结束）'),
(N'vehicle_runtime', N'route_cancel_mode', N'已请求取消的方式'),
(N'vehicle_runtime', N'route_state_since_utc', N'路线状态进入时刻（UTC）'),
(N'vehicle_runtime', N'route_state_detail', N'路线状态说明'),
(N'vehicle_runtime', N'draining', N'收尾中（冗余投影）'),
(N'vehicle_runtime', N'cancel_requested', N'已请求取消（冗余投影）'),
(N'vehicle_runtime', N'completion_seen', N'Completed 已先到、等终点确认'),
(N'vehicle_runtime', N'dispatch_state', N'待发命令状态 None/Prepared/Sent/Accepted/Unknown'),
(N'vehicle_runtime', N'commit_version', N'车辆级路线提交版本'),
(N'vehicle_runtime', N'dispatch_command_id', N'待发命令幂等号'),
(N'vehicle_runtime', N'dispatch_route_id', N'待发命令所属路线'),
(N'vehicle_runtime', N'dispatch_commit_version', N'待发命令提交版本'),
(N'vehicle_runtime', N'residual_route_id', N'残余旧路线'),
(N'vehicle_runtime', N'residual_confirmed', N'残余已确认步'),
(N'vehicle_runtime', N'residual_granted', N'残余已许可步'),
(N'vehicle_runtime', N'tail_cells_json', N'车尾格 [{"layer":0,"cell_idx":12}]'),
(N'vehicle_runtime', N'extra_cells_json', N'附加冻结格 [{"layer":0,"cell_idx":12}]'),
(N'vehicle_runtime', N'priority', N'当前活跃作业优先级（无路线 0）'),
(N'vehicle_runtime', N'order_time_utc', N'当前活跃作业定序时间（UTC）'),
(N'vehicle_runtime', N'job_id', N'当前活跃作业号'),
(N'vehicle_runtime', N'active_request_id', N'当前路线请求号'),
(N'vehicle_runtime', N'claim_version', N'当前路线认领版本'),
(N'vehicle_runtime', N'req_request_id', N'请求进展记账：请求号'),
(N'vehicle_runtime', N'req_goal_cell_idx', N'请求进展记账：原目标格'),
(N'vehicle_runtime', N'req_best_distance', N'请求进展记账：最好距离'),
(N'vehicle_runtime', N'req_no_progress', N'请求进展记账：无进展恢复次数'),
(N'vehicle_runtime', N'req_recovery_since_utc', N'请求进展记账：进入自动恢复时刻（UTC）'),
(N'vehicle_runtime', N'req_exhausted', N'请求进展记账：已停止自动恢复'),
(N'vehicle_runtime', N'last_ended_request_id', N'请求墓碑：最近已结束请求'),
(N'vehicle_runtime', N'last_ended_outcome', N'请求墓碑：结局'),
(N'vehicle_runtime', N'last_completed_request_id', N'请求墓碑：最近已完成请求'),
(N'vehicle_runtime', N'device_session_id', N'位置排序基准：会话号'),
(N'vehicle_runtime', N'last_seq', N'位置排序基准：序号'),
(N'vehicle_runtime', N'last_device_utc', N'位置排序基准：设备时间（UTC）'),
(N'vehicle_runtime', N'generation', N'规划依据代次'),
(N'vehicle_runtime', N'version', N'整行快照版本（单调）'),
(N'vehicle_runtime', N'last_operation_id', N'最近安全写操作号（全零=尚无）'),
-- route / route_step
(N'route', NULL, N'调度内核路线（不可变执行产物，不存拍窗）'),
(N'route', N'route_id', N'路线号'),
(N'route', N'rms_id', N'车号'),
(N'route', N'purpose', N'用途 BusinessMove/TemporaryEvasion/AuthorizedRelocation'),
(N'route', N'job_key_version', N'作业定序键版本（NULL=路线无作业上下文）'),
(N'route', N'last_step', N'末步下标'),
(N'route', N'total_duration_seconds', N'计划总时长（秒）'),
(N'route', N'total_cost', N'搜索代价'),
(N'route', N'original_goal_layer', N'原作业目标：层'),
(N'route', N'original_goal_cell_idx', N'原作业目标：格'),
(N'route', N'commit_version', N'所在写组提交版本'),
(N'route', N'continuation_id', N'临时退让续程链号'),
(N'route', N'payload_hash', N'步序内容 SHA-256'),
(N'route_step', NULL, N'调度内核路线逐步内容'),
(N'route_step', N'step', N'步号（下标）'),
(N'route_step', N'move_kind', N'动作 0=MoveStraight/1=Turn90/2=Turn180/3=PickUp/4=DropOff/5=ChangeLayer/6=Wait（第 0 步 NULL）'),
(N'route_step', N'legal_stop', N'合法停点'),
(N'route_step', N'footprint_json', N'本步动作占格 [{"layer":0,"cell_idx":12}]'),
(N'route_step', N'resource_needs_json', N'本步资源需求 [{"kind":1,"layer":0,"resource_id":3}]'),
-- vehicle_intent
(N'vehicle_intent', NULL, N'调度内核排队与续程意图（每车每种类一个 Active 槽）'),
(N'vehicle_intent', N'intent_kind', N'Pending/Continuation'),
(N'vehicle_intent', N'state', N'Active/Consumed/Cancelled'),
(N'vehicle_intent', N'reason', N'排队上次失败原因'),
(N'vehicle_intent', N'purpose', N'排队重试成功后提交的路线用途'),
(N'vehicle_intent', N'timer_retries', N'定时重试次数'),
(N'vehicle_intent', N'manual_required', N'已置待人工'),
(N'vehicle_intent', N'continuation_id', N'续程链号'),
(N'vehicle_intent', N'eligible_since_utc', N'首次具备续程资格时刻（UTC）'),
(N'vehicle_intent', N'accepted_at_utc', N'排队请求被接受时刻（UTC）'),
(N'vehicle_intent', N'queue_deadline_utc', N'续程临时退让全程期限（UTC）'),
-- lease
(N'lease', NULL, N'调度内核资源账本（持有、人工隔离、释放墓碑）'),
(N'lease', N'resource_kind', N'0=Cell/1=Lift/3=ChargingPoint/4=Lane'),
(N'lease', N'resource_id', N'Cell 为格号，其余为资源编码'),
(N'lease', N'owner_rms', N'持有车（人工隔离 -1）'),
(N'lease', N'direction_mask', N'巷道方向 0=None/1=Positive/2=Negative/3=Both'),
(N'lease', N'status', N'0=Held/1=Quarantined/2=Released'),
(N'lease', N'route_id', N'申请时的路线号'),
(N'lease', N'step', N'申请时的步号（隔离 -1）'),
-- 其余表
(N'move_request', NULL, N'调度内核自动业务请求（线 E 写入）'),
(N'kernel_operation', NULL, N'调度内核安全写操作回执'),
(N'kernel_operation', N'committed_version', N'本次提交版本（路线提交=提交版本；签发=已许可步）'),
(N'kernel_audit', NULL, N'调度内核审计（只追加）'),
(N'vehicle_alarm', NULL, N'调度内核告警'),
(N'device_task', NULL, N'调度内核设备任务（同车最多一条 active）'),
(N'device_task', N'state', N'Sent/Completed/Cancelled（线 D 扩展 Prepared/Executing/Unknown）'),
(N'device_task', N'wire_command_id', N'下发命令幂等号');

DECLARE @t SYSNAME, @c SYSNAME, @v NVARCHAR(400);
DECLARE cur CURSOR LOCAL FAST_FORWARD FOR SELECT t, c, v FROM @d;
OPEN cur;
FETCH NEXT FROM cur INTO @t, @c, @v;
WHILE @@FETCH_STATUS = 0
BEGIN
    IF OBJECT_ID(N'dbo.' + @t, N'U') IS NOT NULL AND (@c IS NULL OR COL_LENGTH(N'dbo.' + @t, @c) IS NOT NULL)
    BEGIN
        IF @c IS NULL
        BEGIN
            IF EXISTS (SELECT 1 FROM sys.fn_listextendedproperty(N'MS_Description', N'SCHEMA', N'dbo', N'TABLE', @t, NULL, NULL))
                EXEC sys.sp_updateextendedproperty @name = N'MS_Description', @value = @v, @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = @t;
            ELSE
                EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = @v, @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = @t;
        END
        ELSE
        BEGIN
            IF EXISTS (SELECT 1 FROM sys.fn_listextendedproperty(N'MS_Description', N'SCHEMA', N'dbo', N'TABLE', @t, N'COLUMN', @c))
                EXEC sys.sp_updateextendedproperty @name = N'MS_Description', @value = @v, @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = @t, @level2type = N'COLUMN', @level2name = @c;
            ELSE
                EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = @v, @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = @t, @level2type = N'COLUMN', @level2name = @c;
        END
    END
    FETCH NEXT FROM cur INTO @t, @c, @v;
END
CLOSE cur;
DEALLOCATE cur;
