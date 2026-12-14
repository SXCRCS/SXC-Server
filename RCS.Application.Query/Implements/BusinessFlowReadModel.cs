#nullable enable
using Dapper;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Wms;
using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

// 旧控制单、设备段没有 site_id。只支持 WMS 与 Default 共用的单站 SQL Server。
// 在现有事务上走参数化、可取消的 Dapper 只读查询；避免每单、每段各发一次查询。
internal sealed class BusinessFlowReadModel(IWmsDb wms, IDefaultDb database)
{
    internal const int DeviceLimit = 12;
    internal const int MoveLimit = 4;

    private const string Sql = """
        ;WITH controls AS (
          SELECT CONTROL_ID AS Id, CONTROL_TASK_TYPE AS Kind, CONTROL_STATUS AS State,
                 START_WAREHOUSE_CODE AS Wh1, START_DEVICE_CODE AS Point1,
                 END_WAREHOUSE_CODE AS Wh2, END_DEVICE_CODE AS Point2,
                 CONTROL_BEGIN_TIME AS Began, CONTROL_END_TIME AS Ended, 0 AS Archive
          FROM dbo.IO_CONTROL WHERE CONTROL_ID IS NOT NULL
          UNION ALL
          SELECT h.CONTROL_ID, h.CONTROL_TASK_TYPE, h.CONTROL_STATUS,
                 h.START_WAREHOUSE_CODE,h.START_DEVICE_CODE,h.END_WAREHOUSE_CODE,h.END_DEVICE_CODE,
                 COALESCE(TRY_CONVERT(datetime2(7), t.B, 126), TRY_CONVERT(datetime2(7), t.B, 121), TRY_CONVERT(datetime2(7), t.B, 111)),
                 COALESCE(TRY_CONVERT(datetime2(7), t.E, 126), TRY_CONVERT(datetime2(7), t.E, 121), TRY_CONVERT(datetime2(7), t.E, 111)), 1
          FROM dbo.IO_CONTROL_HIS h
          CROSS APPLY (SELECT NULLIF(LTRIM(RTRIM(h.CONTROL_BEGIN_TIME)), N'') AS B,
                              NULLIF(LTRIM(RTRIM(h.CONTROL_END_TIME)), N'') AS E) t
          WHERE h.CONTROL_ID IS NOT NULL AND (h.INTERFACE2 IS NULL OR h.INTERFACE2 <> '2')
            AND NOT EXISTS (SELECT 1 FROM dbo.IO_CONTROL a WHERE a.CONTROL_ID=h.CONTROL_ID)
        ), ranked AS (
          SELECT c.*, COUNT_BIG(*) OVER (PARTITION BY Id) AS Copies,
                 ROW_NUMBER() OVER (PARTITION BY Id ORDER BY
                    CASE WHEN State=999 AND Ended IS NOT NULL THEN 0 ELSE 1 END,
                    Ended DESC, Kind, Began DESC, State, Wh1, Point1, Wh2, Point2) AS rn
          FROM controls c
        ), page AS (
          SELECT TOP (@Limit) *, ROW_NUMBER() OVER (ORDER BY Archive,
            CASE WHEN State=900 OR (State=999 AND Ended IS NOT NULL) THEN 1 ELSE 0 END,
            COALESCE(Ended,Began) DESC, Id DESC) AS SortKey
          FROM ranked WHERE rn=1 ORDER BY SortKey
        )
        SELECT p.Id,p.Kind,p.State,p.Wh1,p.Point1,p.Wh2,p.Point2,p.Ended,p.Archive,p.Copies,
               d.TASK_ID AS DeviceId,d.TASK_ORDER AS Ord,d.TASK_NUMBER AS Number,d.TASK_STATUS AS DeviceState,
               d.TASK_START_DEVICE AS StartDevice,d.TASK_END_DEVICE AS EndDevice,
               d.SameNumber,t.Bindings,CASE WHEN t.BoundGroup=p.Id THEN t.BoundId END AS BoundId,t.Created,
               j.job_id AS JobId,j.kind AS JobKind,j.status AS JobState,j.claim_version AS Claim,
               j.claimed_by AS ClaimedBy,j.request_id AS CurrentRequest,j.order_time_utc AS OrderUtc,
               j.updated_at_utc AS UpdatedUtc,j.created_at_utc AS CreatedUtc,
               m.request_id AS RequestId,m.rms_id AS Vehicle,m.segment AS Segment,m.state AS MoveState,
               m.outcome AS Outcome,m.submitted_at_utc AS SubmittedUtc,m.updated_at_utc AS MoveUtc,
               r.route_id AS RouteId,r.last_step AS LastStep,
               CASE WHEN v.confirmed_route_id=r.route_id THEN v.confirmed_step END AS Confirmed,
               CASE WHEN v.granted_route_id=r.route_id THEN v.granted_step END AS Granted
        FROM page p
        OUTER APPLY (
          SELECT TOP (@DeviceRows) a.TASK_ID,a.TASK_ORDER,a.TASK_NUMBER,a.TASK_STATUS,
                 a.TASK_START_DEVICE,a.TASK_END_DEVICE,
                 COUNT_BIG(*) OVER (PARTITION BY a.TASK_NUMBER) AS SameNumber
          FROM dbo.T_DEVICE_TASK a WHERE p.Archive=0 AND p.Copies=1 AND a.TASK_GROUP=p.Id
          ORDER BY a.TASK_ORDER,a.TASK_ID
        ) d
        OUTER APPLY (
          SELECT COUNT_BIG(*) AS Bindings, MAX(b.Relative_task_no) AS BoundGroup,
                 MAX(b.job_id) AS BoundId, MAX(b.create_time) AS Created
          FROM dbo.rms_tasks b
          WHERE d.TASK_NUMBER>0 AND b.Task_no=d.TASK_NUMBER
        ) t
        LEFT JOIN dbo.kernel_job j ON t.Bindings=1 AND t.BoundGroup=p.Id AND d.SameNumber=1
          AND j.site_id=@Site AND j.site_id COLLATE Latin1_General_100_BIN2 = @Site
          AND DATALENGTH(j.site_id) = DATALENGTH(@Site) AND j.job_id=t.BoundId
        OUTER APPLY (
          SELECT TOP (@MoveRows) a.request_id,a.rms_id,a.segment,a.state,a.outcome,a.submitted_at_utc,
                 a.updated_at_utc,a.current_route_id,a.expected_build_id,a.expected_config_version
          FROM dbo.move_request a WHERE a.site_id=@Site AND a.site_id COLLATE Latin1_General_100_BIN2 = @Site
          AND DATALENGTH(a.site_id) = DATALENGTH(@Site) AND a.job_id=j.job_id
            AND a.claim_version=j.claim_version AND j.claim_version>0
          ORDER BY a.segment,a.submitted_at_utc,a.request_id
        ) m
        LEFT JOIN dbo.route r ON r.site_id=@Site AND r.site_id COLLATE Latin1_General_100_BIN2 = @Site
          AND DATALENGTH(r.site_id) = DATALENGTH(@Site) AND r.route_id=m.current_route_id AND r.job_id=j.job_id
          AND r.claim_version=j.claim_version AND r.request_id=m.request_id AND r.rms_id=m.rms_id
          AND r.build_id=m.expected_build_id AND r.config_version=m.expected_config_version
        LEFT JOIN dbo.vehicle_runtime v ON m.state='Admitted' AND v.site_id=@Site AND v.site_id COLLATE Latin1_General_100_BIN2 = @Site
          AND DATALENGTH(v.site_id) = DATALENGTH(@Site) AND v.job_id=j.job_id
          AND v.claim_version=j.claim_version AND v.rms_id=r.rms_id AND v.current_route_id=r.route_id
          AND v.active_request_id=m.request_id
        ORDER BY p.SortKey,d.TASK_ORDER,d.TASK_ID,m.segment,m.submitted_at_utc,m.request_id;
        """;

    internal async Task<IReadOnlyList<TraceRow>> ReadAsync(string site, int limit, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        var local = database.Context;
        await WebReadSite.RequireSharedDatabaseAsync(wms.Context, local, stop).ConfigureAwait(false);
        var command = new CommandDefinition(WebReadSite.SiteGuard + Sql, new { Site = WebReadSite.SiteKey(site), Limit = limit,
            DeviceRows = DeviceLimit + 1, MoveRows = MoveLimit + 1 }, local.Transaction,
            commandTimeout: 5, commandType: CommandType.Text, cancellationToken: stop);
        return (await local.Connection.QueryAsync<TraceRow>(command).ConfigureAwait(false)).AsList();
    }
}

// 原始行仅供投影，绝不作为接口输出。
internal sealed class TraceRow
{
    public int Id { get; set; }
    public int? Kind { get; set; }
    public int? State { get; set; }
    public string? Wh1 { get; set; }
    public string? Point1 { get; set; }
    public string? Wh2 { get; set; }
    public string? Point2 { get; set; }
    public DateTime? Ended { get; set; }
    public int Archive { get; set; }
    public long Copies { get; set; }
    public int? DeviceId { get; set; }
    public int? Ord { get; set; }
    public int? Number { get; set; }
    public string? DeviceState { get; set; }
    public string? StartDevice { get; set; }
    public string? EndDevice { get; set; }
    public long? SameNumber { get; set; }
    public long Bindings { get; set; }
    public string? BoundId { get; set; }
    public DateTime? Created { get; set; }
    public string? JobId { get; set; }
    public string? JobKind { get; set; }
    public string? JobState { get; set; }
    public long? Claim { get; set; }
    public int? ClaimedBy { get; set; }
    public string? CurrentRequest { get; set; }
    public DateTime? OrderUtc { get; set; }
    public DateTime? UpdatedUtc { get; set; }
    public DateTime? CreatedUtc { get; set; }
    public string? RequestId { get; set; }
    public int? Vehicle { get; set; }
    public int? Segment { get; set; }
    public string? MoveState { get; set; }
    public string? Outcome { get; set; }
    public DateTime? SubmittedUtc { get; set; }
    public DateTime? MoveUtc { get; set; }
    public string? RouteId { get; set; }
    public int? LastStep { get; set; }
    public int? Confirmed { get; set; }
    public int? Granted { get; set; }
}
