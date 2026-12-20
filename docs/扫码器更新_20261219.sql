-- 扫码器换成现场最新的 7 台（2026-12-19）。协议不变：ScannerStandardDriver，30 字节，读写都在 DB2，应答写第 0 字节 = 2。
--   17001：12011    17002：12015    17003：12010
--   37001：32015    37002：32013    37003：32011    37004：32010
-- 地址沿用扫码器区（从 DB2.876 起，按设备号连续排，每台 30 字节），输送机 / 穿梭车 / 提升机的地址不动。
-- 旧的扫码器行先备份到 T_DEVICE_MAIN_SCANNER_BAK_20261219。可重复执行。执行后重启后端。
SET XACT_ABORT ON;
BEGIN TRAN;

IF OBJECT_ID(N'dbo.T_DEVICE_MAIN_SCANNER_BAK_20261219', N'U') IS NULL
    SELECT * INTO dbo.T_DEVICE_MAIN_SCANNER_BAK_20261219 FROM dbo.T_DEVICE_MAIN WHERE DEVICE_TYPE = 'Scanner';

DELETE FROM dbo.T_DEVICE_MAIN WHERE DEVICE_TYPE = 'Scanner';

INSERT INTO dbo.T_DEVICE_MAIN
    (DEVICE_ID, DEVICE_TYPE, DEVICE_DRIVER, DEVICE_PARAMS, DEVICE_ROUTES, DEVICE_CAPACITY, DEVICE_LOADED, DEVICE_STATUS,
     DEVICE_STATUS_TIME, DEVICE_ERROR, DEVICE_TASK, DEVICE_LOCK, DEVICE_DATA, DEVICE_FLAG, CREATE_TIME, UPDATE_TIME)
SELECT v.Id, 'Scanner', 'ScannerStandardDriver',
       CONCAT('{"connection":"SiemensPlcConnection","server":"S7 connection_1","readTag":"DB2.', v.Ofs, ',b,30","writeTag":"DB2.', v.Ofs,
              ',b,30","conveyor":', v.Conveyor, ',"trigger":1,"warehouse":1}'),
       '', 1, 0, 'Idle', GETDATE(), 0, 0, '', '{"flag":0,"size":0,"weight":"0.0000","barcode":"","kind":7}', 1, GETDATE(), GETDATE()
FROM (VALUES ('17001', 876, 12011), ('17002', 906, 12015), ('17003', 936, 12010),
             ('37001', 966, 32015), ('37002', 996, 32013), ('37003', 1026, 32011), ('37004', 1056, 32010)) v(Id, Ofs, Conveyor);

COMMIT;

SELECT DEVICE_ID, DEVICE_DRIVER, DEVICE_PARAMS FROM dbo.T_DEVICE_MAIN WHERE DEVICE_TYPE = 'Scanner' ORDER BY DEVICE_ID;
