-- shk 2026-12-16（库 SSRCS_SXC_NEW_TEST），可重复执行
SET XACT_ABORT ON;

-- 1. 路由边加发送检测列（和迁移 Version_008 相同，服务启动时也会自动加）
IF COL_LENGTH(N'dbo.T_DEVICE_ROUTE', N'ROUTE_CHECK') IS NULL
    ALTER TABLE dbo.T_DEVICE_ROUTE ADD ROUTE_CHECK NVARCHAR(500) NULL;
GO

BEGIN TRAN;

-- 2. 穿梭车避让位：11001 停 12010，31001 停 32006
UPDATE T_DEVICE_MAIN SET DEVICE_PARAMS = JSON_MODIFY(DEVICE_PARAMS, '$.park', '12010'), UPDATE_TIME = GETDATE() WHERE DEVICE_ID = '11001';
UPDATE T_DEVICE_MAIN SET DEVICE_PARAMS = JSON_MODIFY(DEVICE_PARAMS, '$.park', '32006'), UPDATE_TIME = GETDATE() WHERE DEVICE_ID = '31001';

-- 3. 站台逻辑有货格（WCS_CELL）：给"穿梭车放货站台"各补一行
--    cell_code = ST-设备号，cell_code_wms = 设备号，is_delete = 0（无逻辑有货）
--    f_x / f_y / f_z 留空：内核建地图只取坐标齐全的格，这些行不会进地图；cell_type = -1（禁用格），不会被当货位用
DECLARE @base BIGINT = (SELECT ISNULL(MAX(cell_Id), 0) FROM WCS_CELL);
INSERT INTO WCS_CELL (cell_Id, ware_house, cell_code, cell_code_wms, cell_type, cell_status, run_status, run_status_rms, is_delete, create_time, update_time, ReserveStorge, coefficient)
SELECT @base + ROW_NUMBER() OVER (ORDER BY s.DEVICE_ID), '1', 'ST-' + s.DEVICE_ID, s.DEVICE_ID, -1, 0, 0, 0, 0, GETDATE(), GETDATE(), 0, 0
FROM (
    -- 穿梭车出发的边，终点就是放货站台
    SELECT DISTINCT r.ROUTE_END AS DEVICE_ID
    FROM T_DEVICE_ROUTE r
    JOIN T_DEVICE_MAIN m ON m.DEVICE_ID = r.ROUTE_START AND m.DEVICE_TYPE = 'Rgv'
) s
WHERE NOT EXISTS (SELECT 1 FROM WCS_CELL c WHERE c.cell_code_wms = s.DEVICE_ID);

COMMIT;

SELECT cell_Id, cell_code, cell_code_wms, cell_type, is_delete FROM WCS_CELL WHERE cell_code LIKE 'ST-%' ORDER BY cell_code_wms;
SELECT DEVICE_ID, JSON_VALUE(DEVICE_PARAMS, '$.park') AS PARK FROM T_DEVICE_MAIN WHERE DEVICE_TYPE = 'Rgv';
