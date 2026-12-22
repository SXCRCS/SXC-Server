-- 新增两台输送机 14001、34001（库 SSRCS_SXC_NEW_TEST，2026-12-21）
-- 普通输送机：Conveyor / ConveyorStandardDriver / 10 字节，参数写法同 12001。
-- 地址排在最后（扫码器 37004 的 DB2.1056~1085 之后），读 DB2、写 DB1 同偏移；原有设备的地址一个都不动。
--   14001：DB2.1086 / DB1.1086    34001：DB2.1096 / DB1.1096
-- 暂无路线，DEVICE_ROUTES 为空。可重复执行（已有的不再插）。执行后重启后端。
SET XACT_ABORT ON;
BEGIN TRAN;

INSERT INTO dbo.T_DEVICE_MAIN
    (DEVICE_ID, DEVICE_TYPE, DEVICE_DRIVER, DEVICE_PARAMS, DEVICE_ROUTES, DEVICE_CAPACITY, DEVICE_LOADED, DEVICE_STATUS,
     DEVICE_STATUS_TIME, DEVICE_ERROR, DEVICE_TASK, DEVICE_LOCK, DEVICE_DATA, DEVICE_FLAG, CREATE_TIME, UPDATE_TIME)
SELECT v.Id, 'Conveyor', 'ConveyorStandardDriver',
       CONCAT('{"connection":"SiemensPlcConnection","server":"S7 connection_1","readTag":"DB2.', v.Ofs, ',b,10","writeTag":"DB1.', v.Ofs, ',b,10","loadSensor":1}'),
       '', 1, 0, 'Offline', GETDATE(), 0, 0, '', '{}', 1, GETDATE(), GETDATE()
FROM (VALUES ('14001', 1086), ('34001', 1096)) v(Id, Ofs)
WHERE NOT EXISTS (SELECT 1 FROM dbo.T_DEVICE_MAIN m WHERE m.DEVICE_ID = v.Id);

COMMIT;

-- 结果。DEVICE_ID 是字符串，要按设备号大小排必须转成数字
SELECT DEVICE_ID, DEVICE_TYPE, DEVICE_DRIVER, DEVICE_PARAMS FROM dbo.T_DEVICE_MAIN ORDER BY CAST(DEVICE_ID AS bigint);
