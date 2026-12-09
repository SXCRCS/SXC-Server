-- shk：调度内核线 C 表 / 列说明（MS_Description）；存在则更新、不存在则添加，脚本可以重复执行【迁移方案§2.3.9】
DECLARE @d TABLE (t SYSNAME NOT NULL, c SYSNAME NULL, v NVARCHAR(400) NOT NULL);
INSERT INTO @d (t, c, v) VALUES
(N'vehicle_runtime', N'req_goal_layer', N'请求进展记账：原目标所在层'),
(N'route_step', N'fixed_sec', N'动作固定耗时（秒，提升机换层）'),
(N'site_config', NULL, N'调度内核场地配置发布记录（每次发布一行，不可变）'),
(N'site_config', N'config_version', N'配置版本（与 build_id 同步递增）'),
(N'site_config', N'build_id', N'地图版本'),
(N'site_config', N'width', N'每层网格宽（X 格数）'),
(N'site_config', N'height', N'每层网格高（Y 格数）'),
(N'site_config', N'layers_json', N'层号列表（按层序号）'),
(N'site_config', N'site_rules_json', N'场地规则：字典归属、提升机、避让点、安全区、阈值'),
(N'site_config', N'content_hash', N'发布内容 SHA-256（内容不变沿用 build_id）'),
(N'cell', NULL, N'调度内核发布的地图格（按 build_id）'),
(N'cell', N'cell_idx', N'本层格号 = y × width + x'),
(N'cell', N'cell_code', N'格码（层-X-Y）'),
(N'cell', N'cell_type', N'0=Wall/1=Road/2=Lane/3=Cell/4=Inbound/5=Outbound/6=Charger'),
(N'cell', N'default_axis', N'默认轴 0=Main(X)/1=Cross(Y)'),
(N'cell', N'no_stop', N'禁停格（不能作段尾 / 临时停点）'),
(N'cell', N'key_cell', N'关键格（空闲车不长期停）'),
(N'lane', NULL, N'调度内核巷道（方向锁 / 尽头独占）'),
(N'lane', N'dead_end', N'尽头巷道（只有一头接母轨，执行期独占）'),
(N'lane_cell', NULL, N'调度内核巷道成员格'),
(N'zone', NULL, N'调度内核区域限额'),
(N'zone_cell', NULL, N'调度内核区域成员格'),
(N'resource_definition', NULL, N'调度内核资源定义（提升机 / 充电位等）'),
(N'resource_definition', N'layer', N'所在层（跨层提升机为 -1）'),
(N'resource_definition', N'cells_json', N'成员格 [{"layer":1,"cell_idx":12}]'),
(N'resource_definition', N'params_json', N'资源参数（提升机：每层秒数、固定耗时、能否载载货车）');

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
