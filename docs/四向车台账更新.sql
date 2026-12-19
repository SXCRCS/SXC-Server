-- 2026-12-18 四向车台账更新：rms_vehicles 只留 T_DEVICE_MAIN 里登记的四向车（现场 13 台，1001~1013），旧车行删掉。
-- 前提：程序已启动过一次（Version_010 迁移已执行：四向车进了 T_DEVICE_MAIN，rms_vehicles 已补齐 13 行）。
-- 先停服务再执行。可重复执行；校验不过整体回滚。旧数据备份在 rms_vehicles_BAK_20261218。
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRAN;

IF (SELECT COUNT(*) FROM dbo.T_DEVICE_MAIN WHERE DEVICE_TYPE = 'FourWayVehicle') <> 13
    THROW 51020, N'T_DEVICE_MAIN 里的四向车不是 13 台，先确认 Version_010 迁移已执行', 1;

-- 旧车还有没结束的任务时不能删
IF EXISTS (SELECT 1 FROM dbo.rms_tasks t
           WHERE t.rms_id <> 0 AND EXISTS (SELECT 1 FROM dbo.rms_vehicles v WHERE v.rms_id = t.rms_id)
             AND NOT EXISTS (SELECT 1 FROM dbo.T_DEVICE_MAIN m WHERE m.DEVICE_TYPE = 'FourWayVehicle' AND m.DEVICE_ID = CAST(t.rms_id AS varchar(10))))
    THROW 51021, N'旧车号在 rms_tasks 里还有任务，先处理完再清理', 1;

IF OBJECT_ID(N'dbo.rms_vehicles_BAK_20261218', N'U') IS NULL
    SELECT * INTO dbo.rms_vehicles_BAK_20261218 FROM dbo.rms_vehicles;

-- 要删的每一行都必须已经在备份里
IF EXISTS (SELECT 1 FROM dbo.rms_vehicles v
           WHERE NOT EXISTS (SELECT 1 FROM dbo.T_DEVICE_MAIN m WHERE m.DEVICE_TYPE = 'FourWayVehicle' AND m.DEVICE_ID = CAST(v.rms_id AS varchar(10)))
             AND NOT EXISTS (SELECT 1 FROM dbo.rms_vehicles_BAK_20261218 b WHERE b.rms_id = v.rms_id))
    THROW 51022, N'有要删的车不在备份表 rms_vehicles_BAK_20261218 里，先核对备份', 1;

DELETE v FROM dbo.rms_vehicles v
WHERE NOT EXISTS (SELECT 1 FROM dbo.T_DEVICE_MAIN m WHERE m.DEVICE_TYPE = 'FourWayVehicle' AND m.DEVICE_ID = CAST(v.rms_id AS varchar(10)));
PRINT N'删除旧车行：' + CAST(@@ROWCOUNT AS nvarchar(10));

IF (SELECT COUNT(*) FROM dbo.rms_vehicles) <> 13 OR (SELECT COUNT(DISTINCT rms_id) FROM dbo.rms_vehicles) <> 13
    THROW 51023, N'清理后 rms_vehicles 不是 13 台车', 1;

COMMIT;

SELECT m.DEVICE_ID, JSON_VALUE(m.DEVICE_PARAMS, '$.tcpNo') AS TCP_NO, m.DEVICE_FLAG, v.current_cell, v.current_layer, v.rms_status, v.connected
FROM dbo.T_DEVICE_MAIN m LEFT JOIN dbo.rms_vehicles v ON v.rms_id = CAST(m.DEVICE_ID AS int)
WHERE m.DEVICE_TYPE = 'FourWayVehicle' ORDER BY m.DEVICE_ID;

-- 回退（只还原旧车行）：
-- INSERT INTO dbo.rms_vehicles SELECT b.* FROM dbo.rms_vehicles_BAK_20261218 b WHERE NOT EXISTS (SELECT 1 FROM dbo.rms_vehicles v WHERE v.rms_id = b.rms_id);
