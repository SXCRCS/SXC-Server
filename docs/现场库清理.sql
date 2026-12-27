/*
 现场库清理：把测试库的副本清成可以带到现场的库。

 用法（SSMS 选中副本库后执行，不要在测试库上跑）：
   1. 备份测试库，还原成一个新库（例如 SSRCS_SXC），连到新库。
   2. 停掉连着新库的后端。
   3. 先按 @Execute = 0 跑一遍，看每张表会清多少行。
   4. 改 @TargetDb、@Execute = 1，再跑一遍。

 保留：设备、路由、货位地图、字典、菜单、角色、系统参数、最新一版已发布地图。
 清掉：任务单、指令、接口日志、报警、内核记录、车辆位置、库存标记、逻辑有货、锁、测试账号。
 不要用库里的 P_INIT 清库，它会把输送线、提升机、穿梭车和路由也删掉。
 清完库存全是空的，现场真实库存按盘点结果重新录入。
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @TargetDb  SYSNAME = N'SSRCS_SXC';             -- 必须和当前连接的库一致
DECLARE @Execute   BIT     = 0;                -- 0 = 只看数量，不改；1 = 执行清理
DECLARE @KeepUsers NVARCHAR(MAX) = N'admin';   -- 保留的登录账号，逗号隔开；系统、超级用户（编号 <= 0）总是保留

-- ========== 一、清空的表 ==========
DECLARE @tables TABLE (id INT IDENTITY PRIMARY KEY, name SYSNAME, what NVARCHAR(50));
INSERT INTO @tables (name, what) VALUES
 (N'IO_CONTROL', N'控制单'), (N'IO_CONTROL_HIS', N'控制单历史'), (N'IO_CONTROL_APPLY', N'扫码申请'), (N'IO_CONTROL_APPLY_HIS', N'扫码申请历史'),
 (N'T_DEVICE_TASK', N'设备指令'), (N'device_task', N'四向车指令'), (N'device_task_his', N'四向车指令历史'),
 (N'rms_tasks', N'四向车任务'), (N'rms_tasks_his', N'四向车任务历史'), (N'rms_instructions', N'四向车旧指令'),
 (N'business_flow_trace', N'业务追踪'), (N'business_flow_segment', N'业务追踪分段'),
 (N'T_INF_HIS', N'接口日志'), (N'T_INF_INPUT', N'接口待收'), (N'T_INF_OUTPUT', N'接口待发'),
 (N'T_DEVICE_ERROR', N'设备故障'), (N'vehicle_alarm', N'车辆报警'), (N'vehicle_charge', N'充电记录'), (N'evasion_stat', N'避让统计'),
 (N'T_SYS_LOG', N'系统日志'), (N'T_SYS_SECURITY', N'登录安全'), (N'T_SYS_SECURITY_LOG', N'登录安全日志'), (N'T_SYS_USER_MESSAGE', N'用户消息'), (N'wcs_user_op', N'业务操作日志'),
 (N'site_runtime', N'内核运行状态'), (N'tick_epoch', N'内核启动记录'), (N'vehicle_runtime', N'车辆运行状态'), (N'vehicle_occupancy', N'车辆占用'),
 (N'vehicle_intent', N'车辆意图'), (N'lease', N'格子占用'), (N'claim_fence', N'认领记录'), (N'T_ALG_LEASE', N'旧占用表'),
 (N'route', N'车辆路线'), (N'route_step', N'车辆路线步'), (N'move_request', N'移动请求'), (N'move_request_his', N'移动请求历史'),
 (N'kernel_job', N'内核作业'), (N'kernel_job_his', N'内核作业历史'), (N'kernel_operation', N'内核人工命令'),
 (N'kernel_audit', N'内核审计'), (N'kernel_audit_his', N'内核审计历史'), (N'outbox_msg', N'内核待发消息'), (N'outbox_msg_his', N'内核待发消息历史');

-- ========== 二、执行前检查 ==========
IF @Execute = 1
BEGIN
    IF DB_NAME() <> @TargetDb THROW 51000, N'当前库和 @TargetDb 不一致，没有清理。', 1;
    IF DB_NAME() IN (N'SSRCS_SXC_NEW_TEST', N'master', N'msdb', N'model', N'tempdb') THROW 51001, N'这是测试库或系统库，不允许清理。请在副本上执行。', 1;
    IF EXISTS (SELECT 1 FROM sys.dm_exec_sessions WHERE database_id = DB_ID() AND session_id <> @@SPID AND is_user_process = 1)
        THROW 51002, N'还有别的程序连着这个库（后端或其他查询窗口），先关掉再清理。', 1;
END;
IF OBJECT_ID(N'dbo.WCS_CELL') IS NULL OR OBJECT_ID(N'dbo.T_DEVICE_MAIN') IS NULL OR OBJECT_ID(N'dbo.site_config') IS NULL
    THROW 51003, N'这不是 RCS 的库。', 1;

-- ========== 三、预览 ==========
SELECT t.what AS 内容, t.name AS 表名, SUM(p.rows) AS 将清掉行数
FROM @tables t JOIN sys.partitions p ON p.object_id = OBJECT_ID(N'dbo.' + t.name) AND p.index_id IN (0, 1)
GROUP BY t.id, t.what, t.name HAVING SUM(p.rows) > 0 ORDER BY t.id;

SELECT SUM(IIF(cell_status <> 0, 1, 0)) AS 标着有货的货位, SUM(IIF(ISNULL(pallet_barcode, '-') NOT IN ('-', ''), 1, 0)) AS 留着条码的货位,
       SUM(IIF(is_delete = 1, 1, 0)) AS 逻辑有货, SUM(IIF(ISNULL(run_status_rms, 0) <> 0, 1, 0)) AS 车锁
FROM dbo.WCS_CELL;

SELECT USER_ID, USER_ACCOUNT AS 将删除的账号, USER_NAME FROM dbo.T_SYS_USER
WHERE USER_ID > 0 AND ISNULL(USER_ACCOUNT, '') NOT IN (SELECT TRIM(value) FROM STRING_SPLIT(@KeepUsers, N','));

IF @Execute = 0
BEGIN
    PRINT N'只是预览，没有改数据。确认后把 @Execute 改成 1 再执行。';
    RETURN;
END;

-- ========== 四、清理（一个事务，出错全部回滚） ==========
BEGIN TRANSACTION;

DECLARE @sql NVARCHAR(MAX) = N'';
SELECT @sql += N'TRUNCATE TABLE dbo.' + QUOTENAME(name) + N';' FROM @tables WHERE OBJECT_ID(N'dbo.' + name) IS NOT NULL;
EXEC sys.sp_executesql @sql;

-- 货位：库存、条码、车锁、逻辑有货（is_delete）清掉，地图字段不动
UPDATE dbo.WCS_CELL SET cell_status = 0, run_status = 0, run_status_rms = 0, is_delete = 0,
       pallet_barcode = IIF(pallet_barcode IS NULL, NULL, '-');

-- 设备：运行状态清掉，参数、驱动、启用标记不动；后端连上 PLC 后会重新读
UPDATE dbo.T_DEVICE_MAIN SET DEVICE_LOADED = 0, DEVICE_ERROR = 0, DEVICE_TASK = 0, DEVICE_LOCK = '', DEVICE_DATA = '{}',
       DEVICE_STATUS = IIF(DEVICE_TYPE = 'Laneway', DEVICE_STATUS, 'Offline');
UPDATE dbo.rms_vehicles SET current_cell = '-', real_cell = '-', connected = 0, task_no = 0, previousTask_no = 0;

-- 路由：负载和变化记录清掉，路由本身和启用标记不动
UPDATE dbo.T_DEVICE_ROUTE SET ROUTE_LOAD = 0, FLAG_CHANGED_AT = NULL, FLAG_CHANGE_SOURCE = NULL, FLAG_CHANGED_BY = NULL, FLAG_CHANGE_DEVICE = NULL,
       HEALTH_CHANGED_AT = NULL, HEALTH_CHANGE_DEVICE = NULL, HEALTH_CHANGE_STATE = NULL, HEALTH_CHANGE_ERROR = NULL;

-- 已发布地图：只留最新一版
SET @sql = N'';
SELECT @sql += N'DELETE x FROM dbo.' + QUOTENAME(v.name) + N' x WHERE x.build_id < (SELECT MAX(c.build_id) FROM dbo.site_config c WHERE c.site_id = x.site_id);'
FROM (VALUES (1, N'cell'), (2, N'lane'), (3, N'lane_cell'), (4, N'resource_definition'), (5, N'zone'), (6, N'zone_cell'), (7, N'site_config')) v(id, name)
WHERE COL_LENGTH(N'dbo.' + v.name, N'build_id') IS NOT NULL ORDER BY v.id;
EXEC sys.sp_executesql @sql;

-- 账号
DELETE FROM dbo.T_SYS_USER WHERE USER_ID > 0 AND ISNULL(USER_ACCOUNT, '') NOT IN (SELECT TRIM(value) FROM STRING_SPLIT(@KeepUsers, N','));
DELETE FROM dbo.T_SYS_USER_ROLE WHERE USER_ID NOT IN (SELECT USER_ID FROM dbo.T_SYS_USER);

-- 测试遗留：临时备份表；让任务循环跑的触发器（已停用，误启用会把完成的任务改回执行中）
DROP TABLE IF EXISTS dbo.T_DEVICE_MAIN_SCANNER_BAK_20261219;
DROP TRIGGER IF EXISTS dbo.TR_Task_Status_999_Handler;

-- 清理后校验，不对就整个回滚
IF EXISTS (SELECT 1 FROM dbo.WCS_CELL WHERE cell_status <> 0 OR is_delete = 1 OR ISNULL(run_status_rms, 0) <> 0) THROW 51010, N'货位没清干净，已回滚。', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.T_DEVICE_MAIN) OR NOT EXISTS (SELECT 1 FROM dbo.T_DEVICE_ROUTE) OR NOT EXISTS (SELECT 1 FROM dbo.site_config) THROW 51011, N'配置表是空的，已回滚。', 1;
IF NOT EXISTS (SELECT 1 FROM dbo.T_SYS_USER WHERE USER_ID >= 0) THROW 51012, N'没有可登录的账号，已回滚。', 1;

COMMIT TRANSACTION;

-- 把已删数据在页面里的残留也抹掉（里面有别的项目的记录）
EXEC sys.sp_clean_db_free_space @dbname = @TargetDb;

SELECT (SELECT COUNT(*) FROM dbo.T_DEVICE_MAIN) AS 设备, (SELECT COUNT(*) FROM dbo.T_DEVICE_ROUTE) AS 路由, (SELECT COUNT(*) FROM dbo.WCS_CELL) AS 货位,
       (SELECT COUNT(*) FROM dbo.sys_dict_data) AS 字典, (SELECT COUNT(*) FROM dbo.T_SYS_MENU) AS 菜单, (SELECT COUNT(*) FROM dbo.T_SYS_USER) AS 账号;
PRINT N'清理完成。';
