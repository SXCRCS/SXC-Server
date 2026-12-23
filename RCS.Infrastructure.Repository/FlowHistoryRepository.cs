#nullable enable
using Kean.Domain.Kernel.TaskFlow;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository;

// 已结束的定时迁入 _his 表，两边都要查：先实时表后历史表，中间刚好被归档的会读到两次，去重即可。
// 读指定场地和有限作业集；绝不使用 GetPendingOutbox/MarkPublished 等恢复接口。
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
        var jobs = (await db.From<kernel_job>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(j => j.site_id == site)
            .OrderBy(j => j.updated_at_utc, Order.Descending)
            .OrderBy(j => j.job_id, Order.Ascending)
            .Take(limit)
            .Select())
            .Concat(await db.From<kernel_job_his>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(j => j.site_id == site)
                .OrderBy(j => j.updated_at_utc, Order.Descending)
                .OrderBy(j => j.job_id, Order.Ascending)
                .Take(limit)
                .Select())
            .OrderByDescending(j => j.updated_at_utc).ThenBy(j => j.job_id, StringComparer.Ordinal)
            .DistinctBy(j => j.job_id)   // 任务号重用时只看最近一次
            .Take(limit).ToArray();
        if (jobs.Length == 0) return [];
        stop.ThrowIfCancellationRequested();
        var ids = jobs.Select(j => j.job_id).ToArray();
        // 每个作业只要最近 24 条事件、12 次移动
        var events = (await db.From<outbox_msg>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(o => o.site_id == site && o.aggregate_type == "Job" && ids.Contains(o.aggregate_id))
            .Select())
            .Concat(await db.From<outbox_msg_his>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(o => o.site_id == site && o.aggregate_type == "Job" && ids.Contains(o.aggregate_id))
                .Select())
            .DistinctBy(o => o.outbox_id)
            .GroupBy(o => o.aggregate_id)
            .SelectMany(g => g.OrderByDescending(o => o.seq).Take(24))
            .ToLookup(o => o.aggregate_id);
        var moves = (await db.From<move_request>().Lock(Infrastructure.Database.Lock.NoLock)
            .Where(m => m.site_id == site && ids.Contains(m.job_id))
            .Select())
            .Concat(await db.From<move_request_his>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(m => m.site_id == site && ids.Contains(m.job_id))
                .Select())
            .DistinctBy(m => m.request_id)
            .GroupBy(m => m.job_id)
            .SelectMany(g => g.OrderByDescending(m => m.submitted_at_utc).ThenBy(m => m.request_id, StringComparer.Ordinal).Take(12))
            .ToArray();
        var builds = moves.Select(m => m.expected_build_id).Where(b => b > 0).Distinct().ToArray();
        var indices = jobs.SelectMany(j => new[]{j.pickup_cell_idx,j.dropoff_cell_idx}).Distinct().ToArray();
        stop.ThrowIfCancellationRequested();
        var cells = new Dictionary<(long,int,int),string>();
        if (builds.Length > 0)
        {
            foreach (var c in await db.From<cell>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(c => c.site_id == site && builds.Contains(c.build_id) && indices.Contains(c.cell_idx))
                .Select()) cells[(c.build_id,c.layer,c.cell_idx)] = c.cell_code;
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
