using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 调度内核只读查询服务实现（直连 DefaultDb 只读表）
    /// </summary>
    public sealed class KernelQueryService(IDefaultDb database) : IKernelQueryService
    {
        public async Task<KernelSiteRuntimeView> GetSiteRuntime(string siteId)
        {
            var schema = database.From<site_runtime>().Lock(Infrastructure.Database.Lock.NoLock);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            var row = (await schema.Select()).FirstOrDefault();
            if (row == null) return null;
            return new KernelSiteRuntimeView
            {
                SiteId = row.site_id,
                WriterInstanceId = row.writer_instance_id,
                FencingToken = row.fencing_token,
                WriterHeartbeatUtc = DateTime.SpecifyKind(row.writer_heartbeat_utc, DateTimeKind.Utc),
                Paused = row.paused,
                PauseReason = row.pause_reason,
                RunState = row.run_state,
                BuildId = row.build_id,
                ConfigVersion = row.config_version,
                Version = row.version,
                UpdatedAtUtc = DateTime.SpecifyKind(row.updated_at_utc, DateTimeKind.Utc),
            };
        }

        public async Task<IEnumerable<KernelVehicleView>> GetVehicles(string siteId, int? rmsId = null)
        {
            var schema = database.From<vehicle_runtime>().Lock(Infrastructure.Database.Lock.NoLock);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            if (rmsId.HasValue) schema = schema.Where(x => x.rms_id == rmsId.Value);
            var rows = (await schema.Select()).OrderBy(x => x.rms_id).ToList();
            var codes = await CellCodesBySite(rows.Select(r => (r.site_id, r.last_layer, r.last_cell_idx)));
            return rows.Select(r => new KernelVehicleView
            {
                SiteId = r.site_id,
                RmsId = r.rms_id,
                ModelId = r.model_id,
                VehicleState = r.vehicle_state,
                VehicleLife = r.vehicle_life,
                Online = r.online,
                LoadState = r.load_state,
                LastLayer = r.last_layer,
                LastCellIdx = r.last_cell_idx,
                CurrentCell = codes[r.site_id].Code(r.last_layer, r.last_cell_idx),
                CurrentRouteId = r.current_route_id,
                ConfirmedStep = r.confirmed_step,
                GrantedStep = r.granted_step,
                RouteStatus = r.route_status,
                JobId = r.job_id,
                Version = r.version,
                UpdatedAtUtc = DateTime.SpecifyKind(r.updated_at_utc, DateTimeKind.Utc),
            }).ToList();
        }

        public async Task<KernelRouteView> GetCurrentRoute(string siteId, int rmsId)
        {
            var vehicles = await database.From<vehicle_runtime>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(x => x.rms_id == rmsId)
                .Select();
            var vehicle = vehicles.FirstOrDefault(x => string.IsNullOrWhiteSpace(siteId) || x.site_id == siteId);
            if (vehicle?.current_route_id is null) return null;

            var actualSite = string.IsNullOrWhiteSpace(siteId) ? vehicle.site_id : siteId;
            var routes = await database.From<route>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(x => x.site_id == actualSite && x.route_id == vehicle.current_route_id)
                .Select();
            var current = routes.FirstOrDefault();
            if (current == null) return null;

            var steps = await database.From<route_step>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(x => x.site_id == actualSite && x.route_id == current.route_id)
                .Select();
            var cells = await database.From<cell>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(x => x.site_id == actualSite && x.build_id == current.build_id)
                .Select();
            var byIndex = cells.ToDictionary(x => (x.layer, x.cell_idx));

            var ordered = steps.OrderBy(x => x.step).ToList();
            var views = ordered.Select(x =>
            {
                byIndex.TryGetValue((x.layer, x.cell_idx), out var position);
                return new KernelRouteStepView
                {
                    Step = x.step,
                    Layer = x.layer,
                    CellIdx = x.cell_idx,
                    CellCode = position?.cell_code,
                    X = position?.x ?? 0,
                    Y = position?.y ?? 0,
                    MoveKind = x.move_kind,
                    LegalStop = x.legal_stop,
                    StopAtEnd = x.stop_at_end,
                };
            }).ToList();

            return new KernelRouteView
            {
                SiteId = actualSite,
                RmsId = vehicle.rms_id,
                RouteId = current.route_id,
                JobId = current.job_id,
                Purpose = current.purpose,
                RouteStatus = vehicle.route_status,
                LastStep = current.last_step,
                ConfirmedStep = vehicle.confirmed_step,
                GrantedStep = vehicle.granted_step,
                Steps = views,
            };
        }

        public async Task<IEnumerable<KernelJobView>> GetJobs(string siteId, bool activeOnly = true, int? limit = 200)
        {
            var schema = database.From<kernel_job>().Lock(Infrastructure.Database.Lock.NoLock);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            // 按状态判断未结束，与内核加载作业的口径一致；不能用 active，待派车（New）的 active 是 false
            if (activeOnly) schema = schema.Where(x => x.status != "Completed" && x.status != "Cancelled");
            var rows = (await schema.OrderBy(x => x.updated_at_utc, Order.Descending).Take(Window(limit, 200)).Select()).ToList();
            if (!activeOnly)
            {
                // 已结束的定时迁入历史表；两次读之间刚好被归档的会读到两次，去重即可
                var archived = database.From<kernel_job_his>().Lock(Infrastructure.Database.Lock.NoLock);
                if (!string.IsNullOrWhiteSpace(siteId)) archived = archived.Where(x => x.site_id == siteId);
                rows = rows.Concat(await archived.OrderBy(x => x.updated_at_utc, Order.Descending).Take(Window(limit, 200)).Select())
                    .DistinctBy(x => (x.site_id, x.job_id, x.created_at_utc))
                    .OrderByDescending(x => x.updated_at_utc).Take(Window(limit, 200)).ToList();
            }
            var codes = await CellCodesBySite(rows.SelectMany(r => new[]
            {
                (r.site_id, r.pickup_layer, r.pickup_cell_idx), (r.site_id, r.dropoff_layer, r.dropoff_cell_idx)
            }));
            var origins = await new KernelJobOriginReadModel(database).ReadAsync(rows.Select(r => r.job_id));
            var tickets = await new KernelJobTicketReadModel(database).ReadAsync(rows.Select(r => r.job_id));
            return rows.Select(r =>
            {
                var ticket = tickets.GetValueOrDefault(r.job_id);
                return new KernelJobView
                {
                    SiteId = r.site_id,
                    JobId = r.job_id,
                    Kind = r.kind,
                    Status = r.status,
                    Active = r.active,
                    Priority = r.priority,
                    PickupLayer = r.pickup_layer,
                    PickupCellIdx = r.pickup_cell_idx,
                    PickupCellCode = codes[r.site_id].Code(r.pickup_layer, r.pickup_cell_idx),
                    DropoffLayer = r.dropoff_layer,
                    DropoffCellIdx = r.dropoff_cell_idx,
                    DropoffCellCode = codes[r.site_id].Code(r.dropoff_layer, r.dropoff_cell_idx),
                    ControlId = origins.TryGetValue(r.job_id, out var origin) ? origin.ControlId : null,
                    Barcode = origin?.Barcode,
                    TaskNo = ticket?.TaskNo,
                    RelativeTaskNo = ticket?.RelativeTaskNo,
                    PalletBarcode = ticket?.PalletBarcode,
                    TaskLevel = ticket?.TaskLevel,
                    TaskKind = ticket?.TaskKind,
                    TaskStatus = ticket?.Status,
                    Remark = ticket?.Remark,
                    Segment = r.segment,
                    ClaimedBy = r.claimed_by,
                    RequestId = r.request_id,
                    OrderTimeUtc = DateTime.SpecifyKind(r.order_time_utc, DateTimeKind.Utc),
                    UpdatedAtUtc = DateTime.SpecifyKind(r.updated_at_utc, DateTimeKind.Utc),
                };
            }).ToList();
        }

        public async Task<IEnumerable<KernelAlarmView>> GetAlarms(string siteId, int? rmsId = null, int? limit = 100)
        {
            var schema = database.From<vehicle_alarm>().Lock(Infrastructure.Database.Lock.NoLock);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            if (rmsId.HasValue) schema = schema.Where(x => x.rms_id == rmsId.Value);
            var rows = await schema.OrderBy(x => x.at_utc, Order.Descending).Take(Window(limit, 100)).Select();
            return rows.Select(r => new KernelAlarmView
            {
                AlarmId = r.alarm_id,
                SiteId = r.site_id,
                RmsId = r.rms_id,
                Level = r.level,
                Kind = r.kind,
                Message = r.message,
                Code = r.code,
                ParamsJson = r.params_json,
                Layer = r.layer,
                CellIdx = r.cell_idx,
                RouteId = r.route_id,
                AtUtc = DateTime.SpecifyKind(r.at_utc, DateTimeKind.Utc),
                ClearedAtUtc = r.cleared_at_utc.HasValue ? DateTime.SpecifyKind(r.cleared_at_utc.Value, DateTimeKind.Utc) : null,
            }).ToList();
        }

        public async Task<IEnumerable<KernelUserOpView>> GetUserOps(string siteId, int? limit = 100)
        {
            var schema = database.From<wcs_user_op>().Lock(Infrastructure.Database.Lock.NoLock);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            var rows = await schema.OrderBy(x => x.op_id, Order.Descending).Take(Window(limit, 100)).Select();
            return rows.Select(UserOpView).ToList();
        }

        public async Task<(IEnumerable<KernelUserOpView> Items, int Total)> GetUserOpHistory(string opType, string state, string operatorId, string keyword,
            DateTime? fromUtc, DateTime? toUtc, int offset, int limit)
        {
            ISchema<wcs_user_op> Schema()
            {
                var schema = database.From<wcs_user_op>().Lock(Infrastructure.Database.Lock.NoLock);
                if (!string.IsNullOrWhiteSpace(opType)) schema = schema.Where(x => x.op_type == opType);
                if (!string.IsNullOrWhiteSpace(state)) schema = schema.Where(x => x.authorization_state == state);
                if (!string.IsNullOrWhiteSpace(operatorId)) schema = schema.Where(x => x.operator_id.Contains(operatorId));
                if (!string.IsNullOrWhiteSpace(keyword)) schema = schema.Where(x => x.target_id.Contains(keyword) || x.evidence_json.Contains(keyword));
                if (fromUtc.HasValue) schema = schema.Where(x => x.requested_at_utc >= fromUtc.Value);
                if (toUtc.HasValue) schema = schema.Where(x => x.requested_at_utc < toUtc.Value);
                return schema;
            }
            var rows = await Schema().OrderBy(x => x.op_id, Order.Descending).Page(offset, limit).Select();
            var total = (int)(await Schema().Single(x => new { Count = Function.Count(x.op_id) })).Count;
            return (rows.Select(UserOpView).ToList(), total);
        }

        public async Task<IEnumerable<KernelEvasionView>> GetEvasionStats(string siteId, DateTime from, DateTime to)
        {
            var schema = database.From<evasion_stat>().Lock(Infrastructure.Database.Lock.NoLock).Where(x => x.stat_date >= from && x.stat_date <= to);
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            var rows = await schema.Select();
            return rows.GroupBy(x => (x.site_id, x.segment_cell)).Select(g =>
            {
                var last = g.Where(x => x.stat_date == g.Max(y => y.stat_date)).ToList();   // 当天启停过单向的有两行
                return new KernelEvasionView
                {
                    Segment = g.Key.segment_cell,
                    From = last[0].from_code,
                    To = last[0].to_code,
                    Evades = g.Sum(x => x.evades),
                    DelaySeconds = g.Sum(x => x.delay_seconds),
                    HoldSeconds = g.Sum(x => x.hold_seconds),
                    QueueSeconds = g.Sum(x => x.queue_seconds),
                    HeadOn = g.Sum(x => x.head_on),
                    NoSpot = g.Sum(x => x.no_spot),
                    Forward = g.Sum(x => x.forward_count),
                    Backward = g.Sum(x => x.backward_count),
                    OneWay = last.OrderByDescending(x => x.stat_id).First().one_way,
                    Advice = last.Select(x => x.advice).FirstOrDefault(x => !string.IsNullOrEmpty(x)),
                    Days = g.GroupBy(x => x.stat_date).OrderBy(d => d.Key).Select(d => new KernelEvasionDay(d.Key, d.Sum(x => x.delay_seconds + x.hold_seconds + x.queue_seconds))).ToList(),
                };
            }).Where(x => x.Evades > 0 || x.NoSpot > 0 || x.HoldSeconds + x.QueueSeconds > 0 || x.OneWay || x.Advice != null)
              .OrderByDescending(x => x.DelaySeconds + x.HoldSeconds + x.QueueSeconds).ThenByDescending(x => x.NoSpot).ThenBy(x => x.Segment).ToList();
        }

        private static KernelUserOpView UserOpView(wcs_user_op r)
        {
            var evidence = Evidence(r.evidence_json);
            return new KernelUserOpView
            {
                OpId = r.op_id,
                SiteId = r.site_id,
                OperationId = r.operation_id,
                OpType = r.op_type,
                TargetType = r.target_type,
                TargetId = r.target_id,
                OperatorId = r.operator_id,
                Reason = r.reason,
                AuthorizationState = r.authorization_state,
                Cell = evidence?.Cell,
                Layer = evidence?.Layer,
                Message = evidence?.Message,
                RequestedAtUtc = DateTime.SpecifyKind(r.requested_at_utc, DateTimeKind.Utc),
            };
        }

        // evidence_json 里页面要显示的几项；内容不是合法 JSON 时只是不显示，不影响整页
        private sealed record UserOpEvidence(string Cell, int? Layer, string Message);

        private static readonly JsonSerializerOptions EvidenceOptions = new(JsonSerializerDefaults.Web);

        private static UserOpEvidence Evidence(string json)
        {
            try { return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<UserOpEvidence>(json, EvidenceOptions); }
            catch (JsonException) { return null; }
        }

        private const int MaxWindow = 500;

        // 查询窗口在 SQL 侧截断，未传或越界时取默认/上限，避免整表读入内存。
        private static int Window(int? limit, int fallback) => limit is > 0 ? Math.Min(limit.Value, MaxWindow) : fallback;

        // 按站点当前地图版本翻译格码（结果按站点分组，通常只有一个站点）。
        private async Task<Dictionary<string, CellCodeMap>> CellCodesBySite(IEnumerable<(string Site, int Layer, int CellIdx)> keys)
        {
            var cells = new KernelCellCodeReader(database);
            var result = new Dictionary<string, CellCodeMap>();
            foreach (var group in keys.GroupBy(k => k.Site))
            {
                result[group.Key] = await cells.CurrentBuildAsync(group.Key) is long build
                    ? await cells.LoadAsync(group.Key, build, group.Select(k => (k.Layer, k.CellIdx)))
                    : CellCodeMap.Empty;
            }
            return result;
        }
    }
}
