-- shk 2026-12-18：提升机参数按现场重配（库 SSRCS_SXC_NEW_TEST）。原参数是旧项目的（只有 1~3 层，层间线号也不对）。
-- 4 台提升机各对一列层间线，1~11 层：
--   15001 ↔ X2031（提升机格 层-02-01）   15002 ↔ X2032（层-04-01）
--   15003 ↔ X2033（层-07-01）            15004 ↔ X2034（层-09-01）
--   conveyor{层} = 层间线设备号（1 层 12031 … 10 层 102031、11 层 112031），取车 / 送车写给 PLC 的目标输送机号；
--   coord{层}    = 提升机格码（层-X-01），内核据此建提升机（各层 X-Y 相同）。
-- 只重写 coord / conveyor，connection、server、readTag、writeTag 保留。备份 T_DEVICE_MAIN_ELEVATOR_BAK_20261218。
SET XACT_ABORT ON;
SET NOCOUNT ON;
IF OBJECT_ID('T_DEVICE_MAIN_ELEVATOR_BAK_20261218') IS NULL
    SELECT DEVICE_ID, DEVICE_PARAMS INTO T_DEVICE_MAIN_ELEVATOR_BAK_20261218 FROM T_DEVICE_MAIN WHERE DEVICE_TYPE = 'Elevator';

BEGIN TRAN;

;WITH lift AS (
    SELECT * FROM (VALUES ('15001', '02', '1'), ('15002', '04', '2'), ('15003', '07', '3'), ('15004', '09', '4')) v(ID, X, N)
),
layer AS (
    SELECT TOP (11) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS L FROM sys.objects
),
kv AS (
    SELECT lift.ID,
           STRING_AGG(CONCAT('"coord', layer.L, '":"', RIGHT(CONCAT('0', layer.L), 2), '-', lift.X, '-01"'), ',') WITHIN GROUP (ORDER BY layer.L) AS COORDS,
           STRING_AGG(CONCAT('"conveyor', layer.L, '":"', layer.L, '203', lift.N, '"'), ',') WITHIN GROUP (ORDER BY layer.L) AS CONVEYORS
    FROM lift CROSS JOIN layer
    GROUP BY lift.ID
)
UPDATE m
SET DEVICE_PARAMS = CONCAT('{',
        '"connection":', ISNULL('"' + JSON_VALUE(m.DEVICE_PARAMS, '$.connection') + '"', 'null'), ',',
        '"server":', ISNULL('"' + JSON_VALUE(m.DEVICE_PARAMS, '$.server') + '"', 'null'), ',',
        '"readTag":', ISNULL('"' + JSON_VALUE(m.DEVICE_PARAMS, '$.readTag') + '"', 'null'), ',',
        '"writeTag":', ISNULL('"' + JSON_VALUE(m.DEVICE_PARAMS, '$.writeTag') + '"', 'null'), ',',
        kv.COORDS, ',', kv.CONVEYORS, '}'),
    UPDATE_TIME = GETDATE()
FROM T_DEVICE_MAIN m
JOIN kv ON kv.ID = m.DEVICE_ID;

-- 校验：参数是合法 JSON、各层间线设备都存在、提升机格都在 WCS_CELL
IF EXISTS (SELECT 1 FROM T_DEVICE_MAIN WHERE DEVICE_TYPE = 'Elevator' AND ISJSON(DEVICE_PARAMS) = 0)
    THROW 50001, N'提升机参数不是合法 JSON', 1;
IF EXISTS (SELECT 1 FROM T_DEVICE_MAIN e CROSS APPLY OPENJSON(e.DEVICE_PARAMS) k
           WHERE e.DEVICE_TYPE = 'Elevator' AND k.[key] LIKE 'conveyor%' AND NOT EXISTS (SELECT 1 FROM T_DEVICE_MAIN m WHERE m.DEVICE_ID = k.value))
    THROW 50002, N'有层间线设备号在 T_DEVICE_MAIN 里不存在', 1;
IF EXISTS (SELECT 1 FROM T_DEVICE_MAIN e CROSS APPLY OPENJSON(e.DEVICE_PARAMS) k
           WHERE e.DEVICE_TYPE = 'Elevator' AND k.[key] LIKE 'coord%' AND NOT EXISTS (SELECT 1 FROM WCS_CELL c WHERE c.cell_code = k.value))
    THROW 50003, N'有提升机格码在 WCS_CELL 里不存在', 1;

COMMIT;

SELECT DEVICE_ID, DEVICE_PARAMS FROM T_DEVICE_MAIN WHERE DEVICE_TYPE = 'Elevator' ORDER BY DEVICE_ID;
