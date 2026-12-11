-- shk：【P0-A】移动请求账本与认领关闭 fence 的表 / 列说明（MS_Description）；存在则更新、不存在则添加，脚本可以重复执行
DECLARE @d TABLE (t SYSNAME NOT NULL, c SYSNAME NULL, v NVARCHAR(400) NOT NULL);
INSERT INTO @d (t, c, v) VALUES
(N'claim_fence', NULL, N'认领关闭 fence：该认领版本关闭后到达的任何段一律拒绝（只增不删）'),
(N'claim_fence', N'site_id', N'场地'),
(N'claim_fence', N'job_id', N'作业号'),
(N'claim_fence', N'claim_version', N'认领版本'),
(N'claim_fence', N'closed_at_utc', N'关闭时间（UTC）'),
(N'move_request', NULL, N'调度内核移动请求账本（内存账本整行异步落库，payload_json 存完整记录，其余列用于查询与审计）'),
(N'move_request', N'job_id', N'作业号（空 = 无认领的请求，如人工 / 避让）'),
(N'move_request', N'claim_version', N'认领版本（空 = 无认领的请求）'),
(N'move_request', N'purpose', N'准入权限 Business/Charging/Manual/Evasion'),
(N'move_request', N'payload_json', N'完整请求记录 JSON（加载时据此无损还原）'),
(N'move_request', N'state', N'请求状态 Admitted/Rejected/Ended'),
(N'move_request', N'reject_reason', N'拒绝 / 结束原因'),
(N'move_request', N'version', N'账本版本（每次改动加一，库里按版本单调覆盖）'),
(N'move_request', N'outcome', N'结局（请求唯一出口结束后才有）'),
(N'move_request', N'cancel_requested', N'是否已请求取消'),
(N'move_request', N'detail', N'结局说明');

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
