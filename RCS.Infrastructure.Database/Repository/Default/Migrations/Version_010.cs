using System;

namespace Kean.Infrastructure.Database.Repository.Default.Migrations
{
    /// <summary>
    /// shk 2026-12-18：WCS_DEVICE 并入 T_DEVICE_MAIN。
    /// 1. 现场 13 台四向车（1001~1013，车载号 1~13）写入 T_DEVICE_MAIN，DEVICE_TYPE = FourWayVehicle；WCS_DEVICE 里有同号 TCP 车时沿用它的参数；
    /// 2. rms_vehicles 缺的车补一行（内核投影只更新已有的行）；旧车行的清理不在这里做，见 docs/四向车台账更新.sql；
    /// 3. 这里不删旧视图和 WCS_DEVICE：新程序验证通过后执行 docs/删除旧设备视图.sql；充电位只认字典 AllChargingPositions，不进设备表；
    /// 4. P_INIT 清空设备主表时保留四向车。
    /// 任何一步校验不过就抛错，整个迁移回滚。可重复执行；只支持 SqlServer。
    /// </summary>
    [FluentMigrator.Migration(10, "WCS_DEVICE 并入 T_DEVICE_MAIN")]
    [FluentMigrator.Tags("Default")]
    public sealed class Version_010 : Migration
    {
        public override void Up()
        {
            IfDatabase("SqlServer").Execute.Sql(@"
SET XACT_ABORT ON;
DECLARE @msg NVARCHAR(2000), @names NVARCHAR(1500);

-- 一、现场车辆清单
IF OBJECT_ID(N'tempdb..#car') IS NOT NULL DROP TABLE #car;
CREATE TABLE #car (
    ID     VARCHAR(10)   COLLATE DATABASE_DEFAULT NOT NULL PRIMARY KEY,
    DRIVER VARCHAR(50)   COLLATE DATABASE_DEFAULT NOT NULL,
    PARAMS VARCHAR(1000) COLLATE DATABASE_DEFAULT NOT NULL,
    FLAG   BIT           NOT NULL
);
INSERT INTO #car (ID, DRIVER, PARAMS, FLAG)
SELECT CAST(1000 + n AS VARCHAR(10)), 'FourWayVehicleGalaxisDriver',
       '{""connection"":""GalaxisTcpConnection"",""tcpNo"":' + CAST(n AS VARCHAR(3)) + ',""server"":""Galaxis"",""swapXY"":true}', 1
FROM (VALUES (1),(2),(3),(4),(5),(6),(7),(8),(9),(10),(11),(12),(13)) v(n);

IF OBJECT_ID(N'dbo.WCS_DEVICE', N'U') IS NOT NULL
    UPDATE c SET DRIVER = w.DEVICE_DRIVER, PARAMS = w.DEVICE_PARAMS,
                 FLAG = CASE WHEN ISNULL(w.DEVCE_DISABLE, 0) = 0 THEN 1 ELSE 0 END
    FROM #car c
    JOIN dbo.WCS_DEVICE w ON w.DeviceId = CAST(c.ID AS INT)
    WHERE w.DEVICE_DRIVER IS NOT NULL AND ISJSON(w.DEVICE_PARAMS) = 1
      AND JSON_VALUE(w.DEVICE_PARAMS, '$.connection') = 'GalaxisTcpConnection';

-- 二、写入前校验
SET @names = STUFF((SELECT ',' + m.DEVICE_ID FROM dbo.T_DEVICE_MAIN m JOIN #car c ON c.ID = m.DEVICE_ID
                    WHERE m.DEVICE_TYPE <> 'FourWayVehicle' FOR XML PATH('')), 1, 1, '');
IF @names IS NOT NULL
BEGIN
    SET @msg = N'Version_010：车号在 T_DEVICE_MAIN 里已被别的设备占用：' + @names;
    THROW 51010, @msg, 1;
END;

INSERT INTO dbo.T_DEVICE_MAIN (DEVICE_ID, DEVICE_TYPE, DEVICE_DRIVER, DEVICE_PARAMS, DEVICE_ROUTES, DEVICE_CAPACITY, DEVICE_LOADED,
                               DEVICE_STATUS, DEVICE_STATUS_TIME, DEVICE_ERROR, DEVICE_TASK, DEVICE_LOCK, DEVICE_DATA, DEVICE_FLAG, CREATE_TIME, UPDATE_TIME)
SELECT c.ID, 'FourWayVehicle', c.DRIVER, c.PARAMS, '', 1, 0, 'Offline', GETDATE(), 0, 0, '', '{}', c.FLAG, GETDATE(), GETDATE()
FROM #car c
WHERE NOT EXISTS (SELECT 1 FROM dbo.T_DEVICE_MAIN m WHERE m.DEVICE_ID = c.ID);

-- 三、写入后校验：13 台齐全，连接类型、车载号正确且不重复
IF (SELECT COUNT(*) FROM dbo.T_DEVICE_MAIN m JOIN #car c ON c.ID = m.DEVICE_ID WHERE m.DEVICE_TYPE = 'FourWayVehicle') <> 13
    THROW 51011, N'Version_010：T_DEVICE_MAIN 里的四向车不足 13 台', 1;
SET @names = STUFF((SELECT ',' + DEVICE_ID FROM dbo.T_DEVICE_MAIN
                    WHERE DEVICE_TYPE = 'FourWayVehicle'
                      AND (DEVICE_ID LIKE '%[^0-9]%'
                           OR CASE WHEN ISJSON(DEVICE_PARAMS) = 1 THEN ISNULL(JSON_VALUE(DEVICE_PARAMS, '$.connection'), '') ELSE '' END = ''
                           OR ISNULL(TRY_CAST(CASE WHEN ISJSON(DEVICE_PARAMS) = 1 THEN JSON_VALUE(DEVICE_PARAMS, '$.tcpNo') END AS INT), 0) NOT BETWEEN 1 AND 255)
                    FOR XML PATH('')), 1, 1, '');
IF @names IS NOT NULL
BEGIN
    SET @msg = N'Version_010：四向车参数不对（设备号必须是数字，参数要有 connection 和 1~255 的 tcpNo）：' + @names;
    THROW 51012, @msg, 1;
END;
IF EXISTS (SELECT 1 FROM dbo.T_DEVICE_MAIN WHERE DEVICE_TYPE = 'FourWayVehicle' GROUP BY JSON_VALUE(DEVICE_PARAMS, '$.tcpNo') HAVING COUNT(*) > 1)
    THROW 51013, N'Version_010：四向车的车载号 tcpNo 有重复', 1;

-- 四、rms_vehicles 补缺的车：位置取内核最后确认的格；状态先按离线（30），车上线后由内核投影刷新
IF OBJECT_ID(N'dbo.rms_vehicles', N'U') IS NOT NULL
BEGIN
    INSERT INTO dbo.rms_vehicles (rms_id, rms_name, current_cell, real_cell, auto, hand_status, battey, batteing, rms_ip, port, rms_status,
                                  current_layer, jack_status, connected, create_time, update_time, wait_other, split, logging, task_no, previousTask_no)
    SELECT CAST(c.ID AS INT), c.ID, ISNULL(p.cell_code, ''), ISNULL(p.cell_code, ''), 1, 1, 0, 0, '', 0, 30,
           ISNULL(p.last_layer, 1), 0, 1, GETDATE(), GETDATE(), '-', 0, 1, 0, 0
    FROM #car c
    OUTER APPLY (SELECT TOP (1) x.cell_code, r.last_layer
                 FROM dbo.vehicle_runtime r
                 JOIN dbo.cell x ON x.site_id = r.site_id AND x.layer = r.last_layer AND x.cell_idx = r.last_cell_idx
                 WHERE r.rms_id = CAST(c.ID AS INT)
                 ORDER BY x.build_id DESC) p
    WHERE NOT EXISTS (SELECT 1 FROM dbo.rms_vehicles v WHERE v.rms_id = CAST(c.ID AS INT));

    IF (SELECT COUNT(*) FROM dbo.rms_vehicles v JOIN #car c ON v.rms_id = CAST(c.ID AS INT)) <> 13
        THROW 51014, N'Version_010：rms_vehicles 里 1001~1013 不齐或有重复', 1;
END;

-- 五、P_INIT 保留四向车
DECLARE @def NVARCHAR(MAX) = OBJECT_DEFINITION(OBJECT_ID(N'dbo.P_INIT'));
IF CHARINDEX(N'TRUNCATE TABLE T_DEVICE_MAIN;', @def) > 0 AND CHARINDEX(N'CREATE PROCEDURE', @def) > 0
BEGIN
    SET @def = REPLACE(@def, N'TRUNCATE TABLE T_DEVICE_MAIN;', N'DELETE FROM T_DEVICE_MAIN WHERE DEVICE_TYPE <> ''FourWayVehicle'';');
    SET @def = STUFF(@def, CHARINDEX(N'CREATE PROCEDURE', @def), LEN(N'CREATE PROCEDURE'), N'ALTER PROCEDURE');
    EXEC sp_executesql @def;
END;

DROP TABLE #car;
");
            IfDatabase(t => !t.StartsWith("SqlServer", StringComparison.OrdinalIgnoreCase)).Execute.WithConnection((_, _) =>
                throw new NotSupportedException("Version_010（WCS_DEVICE 并入 T_DEVICE_MAIN）只支持 SqlServer，当前库类型不支持"));
        }
    }
}
