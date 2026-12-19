-- 2026-12-18 删除旧设备视图 V_DEVICE_MAIN、RCS_CHARGE，旧表 WCS_DEVICE 改名留底。
-- 前提：Version_010 迁移、docs/四向车台账更新.sql 都已执行，新程序的设备列表、车辆连接验证通过之后再执行。
-- 可重复执行；校验不过整体回滚。
SET NOCOUNT ON;
SET XACT_ABORT ON;
DECLARE @msg nvarchar(2000), @names nvarchar(1500);
BEGIN TRAN;

IF (SELECT COUNT(*) FROM dbo.T_DEVICE_MAIN m JOIN dbo.rms_vehicles v ON v.rms_id = TRY_CAST(m.DEVICE_ID AS int)
    WHERE m.DEVICE_TYPE = 'FourWayVehicle') <> 13
    THROW 51030, N'T_DEVICE_MAIN 和 rms_vehicles 的四向车对不上 13 台，先完成前两步', 1;

-- 库里还有别的视图 / 存储过程用到要删的对象时不继续
SET @names = STUFF((SELECT DISTINCT ',' + OBJECT_NAME(d.referencing_id) FROM sys.sql_expression_dependencies d
                    WHERE d.referenced_entity_name IN (N'V_DEVICE_MAIN', N'RCS_CHARGE', N'WCS_DEVICE')
                      AND OBJECT_NAME(d.referencing_id) NOT IN (N'V_DEVICE_MAIN', N'RCS_CHARGE')
                    FOR XML PATH('')), 1, 1, '');
IF @names IS NOT NULL
BEGIN
    SET @msg = N'这些对象还在用 V_DEVICE_MAIN / RCS_CHARGE / WCS_DEVICE，先改掉它们：' + @names;
    THROW 51031, @msg, 1;
END;

IF OBJECT_ID(N'dbo.V_DEVICE_MAIN', N'V') IS NOT NULL DROP VIEW dbo.V_DEVICE_MAIN;
IF OBJECT_ID(N'dbo.RCS_CHARGE', N'V') IS NOT NULL DROP VIEW dbo.RCS_CHARGE;

IF OBJECT_ID(N'dbo.WCS_DEVICE', N'U') IS NOT NULL
BEGIN
    IF OBJECT_ID(N'dbo.WCS_DEVICE_BAK_20261218') IS NOT NULL
        THROW 51032, N'WCS_DEVICE 和 WCS_DEVICE_BAK_20261218 同时存在，先人工确认留底表', 1;
    EXEC sp_rename N'dbo.WCS_DEVICE', N'WCS_DEVICE_BAK_20261218';
END;

COMMIT;
SELECT name, type_desc FROM sys.objects WHERE name IN (N'V_DEVICE_MAIN', N'RCS_CHARGE', N'WCS_DEVICE', N'WCS_DEVICE_BAK_20261218');
