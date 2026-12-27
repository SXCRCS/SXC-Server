-- 2026-12-27 清空字典“安全门站台”。先确认现场没有安全门，再执行；有安全门的不要执行，改成填正确的格码。
-- 原因：里面是旧地图的格码（如 03-35-20，现在的地图 X 只到 10），12 个里 10 个不在图上，另外 2 个（02-06-19、02-06-20）落在普通货位上，车让路时会被当成不能停的格。
-- 只清空值，不删行。改完重启后端才生效；格号没变，车的位置和没做完的单不受影响。
-- 可重复执行。旧值备份在 sys_dict_data_DOOR_BAK_20261227。
SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRAN;

IF NOT EXISTS (SELECT 1 FROM dbo.sys_dict_data WHERE code = N'安全门站台')
    THROW 51060, N'没有找到字典“安全门站台”，什么都没改', 1;

IF OBJECT_ID(N'dbo.sys_dict_data_DOOR_BAK_20261227', N'U') IS NULL
    SELECT * INTO dbo.sys_dict_data_DOOR_BAK_20261227 FROM dbo.sys_dict_data WHERE code = N'安全门站台';

UPDATE dbo.sys_dict_data SET value = '', update_time = GETDATE() WHERE code = N'安全门站台' AND ISNULL(value, '') <> '';

SELECT code, value, update_time FROM dbo.sys_dict_data WHERE code = N'安全门站台';
COMMIT;
