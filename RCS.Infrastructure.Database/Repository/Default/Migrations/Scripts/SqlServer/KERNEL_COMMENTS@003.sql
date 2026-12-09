-- shk：调度内核线 E 表 / 列说明（MS_Description）；存在则更新、不存在则添加，脚本可以重复执行【迁移方案§2.3.12 E-2】
DECLARE @d TABLE (t SYSNAME NOT NULL, c SYSNAME NULL, v NVARCHAR(400) NOT NULL);
INSERT INTO @d (t, c, v) VALUES
(N'rms_tasks', N'job_id', N'对应的调度内核作业号（桥接入池时回写，空 = 未入内核）'),
(N'kernel_job', NULL, N'调度内核作业库真源（一个作业一行：定义 + 状态，按 job_version 条件更新）'),
(N'kernel_job', N'kind', N'作业种类 Transport/Charging/Relocation'),
(N'kernel_job', N'status', N'作业状态 New/Claimed/Dispatched/Queued/PickedUp/InService/Completed/Closing/Cancelled/ManualRequired'),
(N'kernel_job', N'active', N'活动认领（非 New/Completed/Cancelled），每车 / 每服务点唯一'),
(N'kernel_job', N'priority', N'优先级（大者优先）'),
(N'kernel_job', N'order_time_utc', N'下单时间（排序中键，重试 / 回池不刷新）'),
(N'kernel_job', N'pickup_cell_idx', N'取货格（本层格号）'),
(N'kernel_job', N'pickup_axes', N'取货允许轴（逗号分隔 0=Main/1=Cross，空 = 不限）'),
(N'kernel_job', N'dropoff_cell_idx', N'放货格（本层格号）'),
(N'kernel_job', N'requirement_json', N'车型要求（载重、叉型）'),
(N'kernel_job', N'lane_json', N'作业所在巷道（巷道号、进入端、序号）'),
(N'kernel_job', N'deadline_utc', N'业务期限（UTC，空 = 无）'),
(N'kernel_job', N'job_version', N'作业版本（每次迁移加一，CAS）'),
(N'kernel_job', N'claim_version', N'认领版本（每次重新认领加一，整次认领各段不变）'),
(N'kernel_job', N'segment', N'当前段（1 = 空车去取货，2 = 载货去放货）'),
(N'kernel_job', N'claimed_by', N'认领车号'),
(N'kernel_job', N'request_id', N'当前段业务请求号'),
(N'kernel_job', N'status_since_utc', N'进入当前状态的时刻（UTC）'),
(N'kernel_job', N'queued_since_utc', N'排队起始（UTC）'),
(N'kernel_job', N'unknown_since_utc', N'提交结果未知起始（UTC）'),
(N'kernel_job', N'lost_since_utc', N'内核侧查不到请求的起始（UTC）'),
(N'outbox_msg', NULL, N'业务事件出箱（与业务事实同事务写，消费后置发布时间）'),
(N'outbox_msg', N'aggregate_type', N'聚合类型（Job）'),
(N'outbox_msg', N'event_type', N'事件类型（JobClaimed/JobReleased/JobCompleted/Job{状态}/JobAbortedByDeadlock）'),
(N'outbox_msg', N'payload_json', N'事件内容（认领版本、车号、请求号、说明）'),
(N'outbox_msg', N'seq', N'同场地出箱顺序号（重启后按它续排、按序消费）'),
(N'outbox_msg', N'published_at_utc', N'已消费时刻（空 = 待消费）'),
(N'wcs_user_op', NULL, N'人工操作授权 / 请求记录（执行结果看 kernel_audit）'),
(N'vehicle_occupancy', NULL, N'车辆占用投影（派生、可能落后一个批次，不作许可 / 恢复真源）'),
(N'vehicle_occupancy', N'source', N'来源 Watermark/Tail/Residual/Extra/Quarantine');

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
