-- 2026-12-18 充电位更新：每层一个，共 11 个，WCS_CELL.cell_code_wms = 4001~4011（1~11 层，格码 层-01-02）。
-- 写入字典 AllChargingPositions（内核充电位的唯一来源），替换旧的 15 个。改完重启内核才生效。
-- 可重复执行；校验不过整体回滚。旧值备份在 sys_dict_data_CHARGE_BAK_20261218。
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRAN;

DECLARE @cells TABLE (wms varchar(50), code varchar(50), layer int, type int, deleted int);
INSERT INTO @cells (wms, code, layer, type, deleted)
SELECT cell_code_wms, cell_code, f_z, cell_type, ISNULL(is_delete, 0)
FROM dbo.WCS_CELL WHERE TRY_CAST(cell_code_wms AS int) BETWEEN 4001 AND 4011;

IF (SELECT COUNT(*) FROM @cells) <> 11 OR (SELECT COUNT(DISTINCT wms) FROM @cells) <> 11 OR (SELECT COUNT(DISTINCT code) FROM @cells) <> 11
    THROW 51040, N'WCS_CELL 里 4001~4011 不是正好 11 个格', 1;
IF EXISTS (SELECT 1 FROM @cells WHERE layer <> CAST(wms AS int) - 4000)
    THROW 51041, N'充电位编号和所在层对不上（应为 4001 在 1 层 … 4011 在 11 层）', 1;
IF EXISTS (SELECT 1 FROM @cells WHERE type <> 1 OR deleted <> 0)
    THROW 51042, N'有充电位不是货位型格（cell_type = 1）或已删除，内核不会把它当充电位', 1;
IF (SELECT COUNT(*) FROM dbo.sys_dict_data WHERE code = 'AllChargingPositions') <> 1
    THROW 51043, N'字典 AllChargingPositions 不是正好一行', 1;

IF OBJECT_ID(N'dbo.sys_dict_data_CHARGE_BAK_20261218', N'U') IS NULL
    SELECT * INTO dbo.sys_dict_data_CHARGE_BAK_20261218 FROM dbo.sys_dict_data WHERE code = 'AllChargingPositions';

DECLARE @value varchar(5000) = STUFF((SELECT ';' + code FROM @cells ORDER BY layer FOR XML PATH('')), 1, 1, '');
UPDATE dbo.sys_dict_data SET value = @value, update_time = GETDATE() WHERE code = 'AllChargingPositions' AND ISNULL(value, '') <> @value;

IF (SELECT value FROM dbo.sys_dict_data WHERE code = 'AllChargingPositions') <> @value
    THROW 51044, N'字典没有写成功', 1;

COMMIT;
SELECT code, value, update_time FROM dbo.sys_dict_data WHERE code = 'AllChargingPositions';

-- 回退：
-- UPDATE d SET value = b.value, update_time = GETDATE() FROM dbo.sys_dict_data d JOIN dbo.sys_dict_data_CHARGE_BAK_20261218 b ON b.Id = d.Id;
