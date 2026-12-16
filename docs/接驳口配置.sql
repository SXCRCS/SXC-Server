-- shk 2026-12-16：四向车接驳口输送机配置（库 SSRCS_SXC_NEW_TEST），可重复执行
--
-- 接驳口 X2031~X2034（1~11 层共 44 台）都是双向输送线：
--   驱动统一用 ConveyorStationDualDriver：下一站是巷道 → 生成四向车"从接驳口取货格到货位"的指令；
--                                       下一站是输送机 → 普通送出（命令字 6）。
--   一条线在地图上占两个格（WCS_CELL：cell_code_wms = 设备号 的 层-列-02、层-列-03）：
--     dropCoordinate = 层-列-02：四向车在这里**放货**（出库：巷道 → 接驳口）
--     pickCoordinate = 层-列-03：四向车在这里**取货**（入库：接驳口 → 巷道）
--   用哪个格由路线方向决定，不用另配。
DECLARE @pickY CHAR(2) = '03';   -- 四向车取货格
DECLARE @dropY CHAR(2) = '02';   -- 四向车放货格

SET XACT_ABORT ON;

-- 路由边加动作配方列（和迁移 Version_009 相同）
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'ROUTE_ACTION') IS NULL
    EXEC(N'ALTER TABLE dbo.T_DEVICE_ROUTE ADD ROUTE_ACTION NVARCHAR(100) NULL');

IF OBJECT_ID('T_DEVICE_MAIN_PORT_BAK_20261216') IS NULL
    SELECT DEVICE_ID, DEVICE_DRIVER, DEVICE_PARAMS INTO T_DEVICE_MAIN_PORT_BAK_20261216 FROM T_DEVICE_MAIN WHERE DEVICE_ID LIKE '%203[1-4]';

BEGIN TRAN;

UPDATE m
SET DEVICE_DRIVER = 'ConveyorStationDualDriver',
    DEVICE_PARAMS = JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(m.DEVICE_PARAMS,
        '$.coordinate', NULL),
        '$.pickCoordinate', LEFT(c.cell_code, 6) + @pickY),
        '$.dropCoordinate', LEFT(c.cell_code, 6) + @dropY),
    UPDATE_TIME = GETDATE()
FROM T_DEVICE_MAIN m
CROSS APPLY (SELECT TOP 1 cell_code FROM WCS_CELL WHERE cell_code_wms = m.DEVICE_ID ORDER BY cell_code) c
WHERE m.DEVICE_ID LIKE '%203[1-4]';

COMMIT;

SELECT DEVICE_ID, DEVICE_DRIVER,
       JSON_VALUE(DEVICE_PARAMS, '$.pickCoordinate') AS PICK,
       JSON_VALUE(DEVICE_PARAMS, '$.dropCoordinate') AS DROP_
FROM T_DEVICE_MAIN WHERE DEVICE_ID LIKE '%203[1-4]' ORDER BY CAST(DEVICE_ID AS int);

-- 回退：
-- UPDATE m SET DEVICE_DRIVER = b.DEVICE_DRIVER, DEVICE_PARAMS = b.DEVICE_PARAMS FROM T_DEVICE_MAIN m JOIN T_DEVICE_MAIN_PORT_BAK_20261216 b ON b.DEVICE_ID = m.DEVICE_ID;
