-- 2026-12-18 各层自由避让点更新（1~11 层，每层 2 个，共 22 个，格码 层-X-Y，X 是列、Y 是排）：08-03、05-25。
-- 现场 13 台车，22 个够用；某层不够时车留在原地并告警，再给那一层加格即可。
-- 用途：车充满后离开充电位、空闲车让路、跨层调车时的停车格。改完重启内核才生效。
-- 选格依据（按 WCS_CELL 和已发布地图逐层核对）：都是自己一格一组的死胡同，后面没有别的货位；一层 2 个全停满，其余格仍然都能与提升机互通。
-- 注意：这些格在 WCS_CELL 里是货位，WMS 要停止往这里分配库存。
-- 可重复执行；校验不过整体回滚。旧值备份在 sys_dict_data_PARK_BAK_20261218。
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @msg nvarchar(2000), @names nvarchar(1500);
BEGIN TRAN;

DECLARE @dict TABLE (layer int PRIMARY KEY, code nvarchar(50) COLLATE DATABASE_DEFAULT);
INSERT INTO @dict VALUES (1, N'一层自由避让点'), (2, N'二层自由避让点'), (3, N'三层自由避让点'), (4, N'四层自由避让点'), (5, N'五层自由避让点'), (6, N'六层自由避让点'),
    (7, N'七层自由避让点'), (8, N'八层自由避让点'), (9, N'九层自由避让点'), (10, N'十层自由避让点'), (11, N'十一层自由避让点');
DECLARE @park TABLE (layer int, ord int, code varchar(50) COLLATE DATABASE_DEFAULT);
INSERT INTO @park SELECT d.layer, p.ord, RIGHT('0' + CAST(d.layer AS varchar(2)), 2) + '-' + p.pos
FROM @dict d CROSS JOIN (VALUES (1, '08-03'), (2, '05-25')) p(ord, pos);

-- 每个格都要存在、是货位型、没有 WMS 站台编号、自己一格一组
SET @names = STUFF((SELECT ',' + p.code FROM @park p
                    WHERE NOT EXISTS (SELECT 1 FROM dbo.WCS_CELL c WHERE c.cell_code = p.code AND c.f_z = p.layer AND c.cell_type = 1
                                      AND ISNULL(c.is_delete, 0) = 0 AND ISNULL(c.cell_code_wms, '') = '' AND c.group_cell = c.cell_code)
                    FOR XML PATH('')), 1, 1, '');
IF @names IS NOT NULL
BEGIN
    SET @msg = N'这些格不能当避让点（不存在、不是单格货位，或是站台）：' + @names;
    THROW 51050, @msg, 1;
END;
IF EXISTS (SELECT 1 FROM @park p JOIN dbo.sys_dict_data d ON d.code = 'AllChargingPositions' AND ';' + d.value + ';' LIKE '%;' + p.code + ';%')
    THROW 51051, N'避让点和充电位重复', 1;
IF EXISTS (SELECT 1 FROM dbo.sys_dict_data s JOIN @dict d ON d.code = s.code GROUP BY s.code HAVING COUNT(*) > 1)
    THROW 51052, N'同一层的自由避让点字典有多行，先人工确认', 1;

IF OBJECT_ID(N'dbo.sys_dict_data_PARK_BAK_20261218', N'U') IS NULL
    SELECT s.* INTO dbo.sys_dict_data_PARK_BAK_20261218 FROM dbo.sys_dict_data s JOIN @dict d ON d.code = s.code;

DECLARE @value TABLE (layer int PRIMARY KEY, code nvarchar(50) COLLATE DATABASE_DEFAULT, value varchar(500) COLLATE DATABASE_DEFAULT);
INSERT INTO @value SELECT d.layer, d.code, STUFF((SELECT ';' + p.code FROM @park p WHERE p.layer = d.layer ORDER BY p.ord FOR XML PATH('')), 1, 1, '') FROM @dict d;

UPDATE s SET value = v.value, update_time = GETDATE() FROM dbo.sys_dict_data s JOIN @value v ON v.code = s.code WHERE ISNULL(s.value, '') <> v.value;
DECLARE @id bigint = (SELECT MAX(CASE WHEN ISNULL(Id, 0) > dict_type_id THEN Id ELSE dict_type_id END) FROM dbo.sys_dict_data WITH (UPDLOCK, HOLDLOCK));
INSERT INTO dbo.sys_dict_data (Id, dict_type_id, value, code, order_no, remark, status, create_time, update_time)
SELECT @id + ROW_NUMBER() OVER (ORDER BY v.layer), @id + ROW_NUMBER() OVER (ORDER BY v.layer), v.value, v.code, 100, N'充满离桩、让路、换层的停车格，WMS不要往这里分库存。', 1, GETDATE(), GETDATE()
FROM @value v WHERE NOT EXISTS (SELECT 1 FROM dbo.sys_dict_data s WHERE s.code = v.code);

IF (SELECT COUNT(*) FROM dbo.sys_dict_data s JOIN @value v ON v.code = s.code AND v.value = s.value) <> 11
    THROW 51053, N'11 层的字典没有全部写成功', 1;

COMMIT;
SELECT s.code, s.value FROM dbo.sys_dict_data s JOIN @dict d ON d.code = s.code ORDER BY d.layer;
SELECT p.code AS 现在有货的避让点 FROM @park p JOIN dbo.WCS_CELL c ON c.cell_code = p.code WHERE c.cell_status = 1;

-- 回退：
-- UPDATE s SET value = b.value, update_time = GETDATE() FROM dbo.sys_dict_data s JOIN dbo.sys_dict_data_PARK_BAK_20261218 b ON b.dict_type_id = s.dict_type_id;
-- 四层及以上是新加的行，回退时把它们的 value 置空即可。
