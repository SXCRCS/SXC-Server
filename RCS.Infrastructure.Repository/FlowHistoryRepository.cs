#nullable enable
using Kean.Domain.Kernel.TaskFlow;
using Dapper;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository;

// 每次最多四次批量查询，读指定场地和有限作业集；绝不使用 GetPendingOutbox/MarkPublished 等恢复接口。
public sealed class FlowHistoryRepository(IDefaultDb db) : IFlowHistory
{
    private static DateTime Utc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);

    private static JobFact? Fact(outbox_msg row)
    {
        if (string.IsNullOrWhiteSpace(row.payload_json) || row.payload_json.Length > 8192) return null;
        try {
            using var doc = JsonDocument.Parse(row.payload_json);
            var p = doc.RootElement;
            if (p.ValueKind != JsonValueKind.Object ||
                !p.TryGetProperty("ClaimVersion", out var c) || c.ValueKind != JsonValueKind.Number ||
                !c.TryGetInt64(out long claim)) return null;
            int? car = p.TryGetProperty("RmsId",out var r) && r.ValueKind == JsonValueKind.Number &&
                r.TryGetInt32(out var n) ? n : null;
            return new(row.seq,row.event_type,Utc(row.created_at_utc),claim,car);
        } catch (JsonException) { return null; }
    }

    public async Task<IReadOnlyList<JobHistory>> ReadAsync(string site, int limit, CancellationToken stop)
    {
        if (string.IsNullOrWhiteSpace(site) || limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        stop.ThrowIfCancellationRequested();
        var context = db.Context;
        var key = new DbString { Value = site, IsAnsi = true, Length = 32 };
        Task<IEnumerable<T>> Rows<T>(string sql, object args) => context.Connection.QueryAsync<T>(
            new CommandDefinition(sql, args, context.Transaction, commandTimeout: 5, cancellationToken: stop));
        const string sameSite = """
            site_id = @Site AND site_id COLLATE Latin1_General_100_BIN2 = @Site
            AND DATALENGTH(site_id) = DATALENGTH(@Site)
            """;
        var jobs = (await Rows<kernel_job>($"""
            SELECT TOP (@Limit) job_id,kind,status,claimed_by,claim_version,request_id,pickup_layer,
                   pickup_cell_idx,dropoff_layer,dropoff_cell_idx,created_at_utc,updated_at_utc,status_since_utc
            FROM dbo.kernel_job WHERE {sameSite}
            ORDER BY updated_at_utc DESC, job_id;
            """, new { Site = key, Limit = limit })).ToArray();
        if (jobs.Length == 0) return [];
        var ids = jobs.Select(j => j.job_id).ToArray();
        var args = new { Site = key, Ids = ids };
        var events = (await Rows<outbox_msg>($"""
            SELECT seq,event_type,created_at_utc,aggregate_id,payload_json FROM (
                SELECT seq,event_type,created_at_utc,aggregate_id,
                    CASE WHEN DATALENGTH(payload_json) <= 16384 THEN payload_json END AS payload_json,
                    ROW_NUMBER() OVER(PARTITION BY aggregate_id ORDER BY seq DESC) AS rn
                FROM dbo.outbox_msg WHERE {sameSite} AND aggregate_type = 'Job' AND aggregate_id IN @Ids
            ) AS recent WHERE rn <= 24;
            """, args)).ToLookup(o => o.aggregate_id);
        var moves = (await Rows<move_request>($"""
            SELECT request_id,job_id,claim_version,rms_id,segment,current_route_id,state,outcome,
                   submitted_at_utc,updated_at_utc,expected_build_id FROM (
                SELECT request_id,job_id,claim_version,rms_id,segment,current_route_id,state,outcome,
                       submitted_at_utc,updated_at_utc,expected_build_id,
                       ROW_NUMBER() OVER(PARTITION BY job_id ORDER BY submitted_at_utc DESC,request_id) AS rn
                FROM dbo.move_request WHERE {sameSite} AND job_id IN @Ids
            ) AS recent WHERE rn <= 12;
            """, args)).ToArray();
        var builds = moves.Select(m => m.expected_build_id).Where(b => b > 0).Distinct().ToList();
        var indices = jobs.SelectMany(j => new[]{j.pickup_cell_idx,j.dropoff_cell_idx}).Distinct().ToList();
        stop.ThrowIfCancellationRequested();
        var cells = new Dictionary<(long,int,int),string>();
        if (builds.Count > 0)
        {
            var codes = await Rows<cell>($"""
                SELECT build_id,layer,cell_idx,cell_code FROM dbo.cell
                WHERE {sameSite} AND build_id IN @Builds AND cell_idx IN @Indices;
                """, new { Site = key, Builds = builds, Indices = indices });
            foreach (var c in codes) cells[(c.build_id,c.layer,c.cell_idx)] = c.cell_code;
        }
        return jobs.Select(j =>
        {
            var legs = moves.Where(m => m.job_id == j.job_id && m.claim_version == j.claim_version).ToArray();
            var versions = legs.Select(m => m.expected_build_id).Distinct().ToArray();
            string? Code(int layer,int index) => versions.Length == 1 ? cells.GetValueOrDefault((versions[0],layer,index)) : null;
            return new JobHistory(j.job_id,j.kind,j.status,j.claimed_by,j.claim_version,j.request_id,
                Code(j.pickup_layer,j.pickup_cell_idx),Code(j.dropoff_layer,j.dropoff_cell_idx),
                Utc(j.created_at_utc),Utc(j.updated_at_utc),j.status_since_utc is DateTime since ? Utc(since) : null,
                events[j.job_id].Select(Fact).OfType<JobFact>().ToArray(),
                legs.Select(m => new MoveFact(m.request_id,m.rms_id,m.segment,m.current_route_id,m.state,m.outcome,
                    Utc(m.submitted_at_utc),Utc(m.updated_at_utc))).ToArray());
        }).ToArray();
    }
}
