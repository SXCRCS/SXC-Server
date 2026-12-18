-- shk 2026-12-18：删除旧路径的提升机换层锁（库 SSRCS_SXC_NEW_TEST）
-- 提升机换层改由内核提升机端口全程控制，旧的锁不再使用：
--   1. 表 T_FORCECHANGELAYER（车换层预约锁 / 锁定提升机，旧 AutoGenerate 加锁、手动复位清锁）→ 备份后删除；
--   2. rms_tasks.ChangerLayerLockedIn / ChangerLayerLockedOut（旧接收路径写 5、6 后记的进出车锁）→ 备份后删列；
--      视图 RCS_RMS_TASK 去掉 ChangerLayerLockedOut；4 个覆盖索引的 INCLUDE 里带这两列，按原定义去掉这两列后重建。
-- 备份表：T_FORCECHANGELAYER_BAK_20261218、rms_tasks_CHANGELOCK_BAK_20261218（Task_id + 两列）。
SET XACT_ABORT ON;
SET NOCOUNT ON;

IF OBJECT_ID('T_FORCECHANGELAYER') IS NOT NULL AND OBJECT_ID('T_FORCECHANGELAYER_BAK_20261218') IS NULL
    SELECT * INTO T_FORCECHANGELAYER_BAK_20261218 FROM T_FORCECHANGELAYER;
IF COL_LENGTH('rms_tasks', 'ChangerLayerLockedIn') IS NOT NULL AND OBJECT_ID('rms_tasks_CHANGELOCK_BAK_20261218') IS NULL
    EXEC('SELECT Task_id, ChangerLayerLockedIn, ChangerLayerLockedOut INTO rms_tasks_CHANGELOCK_BAK_20261218 FROM rms_tasks');

BEGIN TRAN;

-- 1. 换层锁表
IF OBJECT_ID('T_FORCECHANGELAYER') IS NOT NULL
    DROP TABLE T_FORCECHANGELAYER;

-- 2. 视图去掉 ChangerLayerLockedOut（其余照原定义）
EXEC('ALTER VIEW dbo.RCS_RMS_TASK
AS
SELECT   dbo.rms_tasks.Task_no, dbo.rms_tasks.Relative_task_no, dbo.rms_tasks.task_kind, dbo.rms_tasks.task_level,
                dbo.rms_tasks.Start_Device, dbo.rms_tasks.Start_cell, dbo.rms_tasks.End_Device, dbo.rms_tasks.End_Cell,
                dbo.rms_tasks.Rms_no, dbo.rms_tasks.status, dbo.rms_vehicles.current_cell, dbo.rms_tasks.remark,
                dbo.rms_tasks.pallet_barcode, dbo.rms_tasks.origin_pallet_barcode, dbo.rms_vehicles.battey, dbo.rms_vehicles.auto,
                dbo.rms_vehicles.hand_status, dbo.rms_vehicles.current_layer, dbo.rms_tasks.br_back, dbo.rms_tasks.create_time,
                dbo.rms_tasks.start_time, dbo.rms_tasks.update_time, dbo.rms_tasks.Start_Z, dbo.rms_tasks.End_Z,
                dbo.rms_tasks.Error_SplitStatus, dbo.rms_tasks.CannelVehical,
                COALESCE (dbo.rms_vehicles.rms_status, 0) AS rms_status, ISNULL
                    ((SELECT   TOP (1) status
                      FROM      dbo.rms_instructions
                      WHERE   (task_no = dbo.rms_tasks.Task_no)), 0) AS instructions_status
FROM      dbo.rms_tasks LEFT OUTER JOIN
                dbo.rms_vehicles ON dbo.rms_tasks.Rms_Id = dbo.rms_vehicles.rms_id');

-- 3. 含这两列的索引：按原定义（键列 + INCLUDE）去掉这两列后重建
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += N'DROP INDEX ' + QUOTENAME(i.name) + N' ON dbo.rms_tasks; CREATE '
     + CASE WHEN i.is_unique = 1 THEN N'UNIQUE ' ELSE N'' END + N'NONCLUSTERED INDEX ' + QUOTENAME(i.name) + N' ON dbo.rms_tasks ('
     + STUFF((SELECT N',' + QUOTENAME(c.name) + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N'' END
              FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0
              ORDER BY ic.key_ordinal FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, N'') + N')'
     + ISNULL(N' INCLUDE (' + STUFF((SELECT N',' + QUOTENAME(c.name)
              FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1
                AND c.name NOT IN ('ChangerLayerLockedIn', 'ChangerLayerLockedOut')
              ORDER BY c.column_id FOR XML PATH(''), TYPE).value('.', 'nvarchar(max)'), 1, 1, N'') + N')', N'')
     + ISNULL(N' WHERE ' + i.filter_definition, N'') + N';' + CHAR(10)
FROM sys.indexes i
WHERE i.object_id = OBJECT_ID('rms_tasks')
  AND EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND c.name IN ('ChangerLayerLockedIn', 'ChangerLayerLockedOut'));
PRINT @sql;
EXEC sp_executesql @sql;

-- 4. 删默认约束和列
SET @sql = N'';
SELECT @sql += N'ALTER TABLE dbo.rms_tasks DROP CONSTRAINT ' + QUOTENAME(dc.name) + N';' + CHAR(10)
FROM sys.default_constraints dc JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
WHERE dc.parent_object_id = OBJECT_ID('rms_tasks') AND c.name IN ('ChangerLayerLockedIn', 'ChangerLayerLockedOut');
EXEC sp_executesql @sql;
IF COL_LENGTH('rms_tasks', 'ChangerLayerLockedIn') IS NOT NULL
    ALTER TABLE dbo.rms_tasks DROP COLUMN ChangerLayerLockedIn, ChangerLayerLockedOut;

COMMIT;

-- 结果
SELECT OBJECT_ID('T_FORCECHANGELAYER') AS 换层锁表, COL_LENGTH('rms_tasks', 'ChangerLayerLockedIn') AS 进车锁列, COL_LENGTH('rms_tasks', 'ChangerLayerLockedOut') AS 出车锁列;
SELECT i.name, COUNT(*) AS 列数 FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
WHERE i.object_id = OBJECT_ID('rms_tasks') AND i.name LIKE 'IX_rms_tasks_%' GROUP BY i.name;
SELECT TOP (1) * FROM RCS_RMS_TASK;
