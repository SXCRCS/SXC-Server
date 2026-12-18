-- shk 2026-12-18：提升机按车换层协议改 16 字节 + 全部设备 DB 地址重排（库 SSRCS_SXC_NEW_TEST）
-- 提升机（Elevator）：协议 DB1 写 16 字节、DB2 读 16 字节；去掉旧参数 instructionSensor（旧发送检测已删）、loadSensor（驱动固定用字节 8.0）。
--                     保留 conveyor{n}（层间线设备号，取车 / 送车目标）、coord{n}（提升机格坐标）。
-- 重排规则（同 2026-12-16）：有读写标签的设备按设备号从小到大连续排，读（DB2）和写（DB1）用同一个偏移；
--   长度：穿梭车 Rgv 16、提升机 Elevator 16、输送机 10；扫码器 Scanner 排最后（30 字节，读写都在 DB2）。巷道 18xx 没有标签，不参与。
-- PLC 的 DB1 / DB2 要按执行后的结果改，服务要重启。
SET XACT_ABORT ON;
IF OBJECT_ID('T_DEVICE_MAIN_PARAMS_BAK_20261218') IS NULL
    SELECT DEVICE_ID, DEVICE_PARAMS INTO T_DEVICE_MAIN_PARAMS_BAK_20261218 FROM T_DEVICE_MAIN;

BEGIN TRAN;

-- 1. 提升机去掉旧参数
UPDATE T_DEVICE_MAIN
SET DEVICE_PARAMS = JSON_MODIFY(JSON_MODIFY(DEVICE_PARAMS, '$.instructionSensor', NULL), '$.loadSensor', NULL),
    UPDATE_TIME = GETDATE()
WHERE DEVICE_TYPE = 'Elevator' AND ISJSON(DEVICE_PARAMS) = 1;

-- 2. 重算偏移
;WITH d AS (
    SELECT DEVICE_ID,
           CASE WHEN DEVICE_TYPE = 'Scanner' THEN 1 ELSE 0 END AS GRP,
           CASE DEVICE_TYPE WHEN 'Rgv' THEN 16 WHEN 'Elevator' THEN 16 WHEN 'Scanner' THEN 30 ELSE 10 END AS LEN
    FROM T_DEVICE_MAIN
    WHERE ISJSON(DEVICE_PARAMS) = 1 AND JSON_VALUE(DEVICE_PARAMS, '$.readTag') IS NOT NULL
),
o AS (
    SELECT DEVICE_ID, GRP, LEN,
           SUM(LEN) OVER (ORDER BY GRP, CAST(DEVICE_ID AS bigint) ROWS UNBOUNDED PRECEDING) - LEN AS OFS
    FROM d
)
UPDATE m
SET DEVICE_PARAMS = JSON_MODIFY(JSON_MODIFY(m.DEVICE_PARAMS,
        '$.readTag',  CONCAT('DB2.', o.OFS, ',b,', o.LEN)),
        '$.writeTag', CONCAT(CASE o.GRP WHEN 1 THEN 'DB2.' ELSE 'DB1.' END, o.OFS, ',b,', o.LEN)),
    UPDATE_TIME = GETDATE()
FROM T_DEVICE_MAIN m
JOIN o ON o.DEVICE_ID = m.DEVICE_ID;

COMMIT;

-- 结果
SELECT DEVICE_ID, DEVICE_TYPE, DEVICE_DRIVER,
       JSON_VALUE(DEVICE_PARAMS, '$.readTag') AS READ_TAG,
       JSON_VALUE(DEVICE_PARAMS, '$.writeTag') AS WRITE_TAG
FROM T_DEVICE_MAIN
WHERE JSON_VALUE(DEVICE_PARAMS, '$.readTag') IS NOT NULL
ORDER BY CASE WHEN DEVICE_TYPE = 'Scanner' THEN 1 ELSE 0 END, CAST(DEVICE_ID AS bigint);
