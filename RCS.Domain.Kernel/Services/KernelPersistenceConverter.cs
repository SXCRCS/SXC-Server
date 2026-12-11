using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 调度内核持久化的显式领域转换器（领域行模型 ↔ 运行期领域对象）：
    /// 零 DB 实体依赖；保持多层坐标换算、JSON schema（layer, cell_idx, kind, resource_id）及 SHA-256 与原版完全兼容。
    /// </summary>
    internal static class KernelPersistenceConverter
    {
        // ==================== 通用 ====================

        internal static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
        internal static DateTime? Utc(DateTime? d) => d is DateTime x ? Utc(x) : null;

        internal static T Parse<T>(string s) where T : struct, Enum => Enum.Parse<T>(s);
        internal static T? ParseOrNull<T>(string? s) where T : struct, Enum => string.IsNullOrEmpty(s) ? null : Enum.Parse<T>(s);

        internal static byte[] Sha256(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));

        /// <summary>格号几何：内核全局格号 ↔ (层, 本层格号)；Map 为空 = 单层恒等换算</summary>
        internal sealed class CellGeo
        {
            private readonly SiteMap? _map;
            private readonly int _fallback;
            internal CellGeo(SiteMap? map, int fallbackLayer) { _map = map; _fallback = fallbackLayer; }
            internal int Layer(int g) => _map?.LayerOf(g) ?? _fallback;
            internal int Local(int g) => _map?.LocalOf(g) ?? g;
            internal int Global(int layer, int local) => _map == null ? local : _map.GlobalOf(layer, local);
            internal bool Valid(int layer) => _map?.HasLayer(layer) ?? layer == _fallback;
        }

        /// <summary>格集合 → [{"layer":L,"cell_idx":本层格号}]；空为 []</summary>
        internal static string CellsJson(CellGeo geo, IEnumerable<int> cells) =>
            JsonSerializer.Serialize(cells.Select(c => new { layer = geo.Layer(c), cell_idx = geo.Local(c) }));

        /// <summary>[{"layer":L,"cell_idx":c}] → 全局格号列表；层不是地图上的合法层就拒绝</summary>
        internal static List<int> ParseCells(string json, CellGeo geo, string what)
        {
            var list = new List<int>();
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(json) ? "[]" : json);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                int layer = e.GetProperty("layer").GetInt32();
                if (!geo.Valid(layer))
                    throw new InvalidOperationException($"{what} 的层 {layer} 不是地图上的合法层，拒绝加载");
                list.Add(geo.Global(layer, e.GetProperty("cell_idx").GetInt32()));
            }
            return list;
        }

        // ==================== vehicle_runtime ====================

        /// <summary>整行快照 → vehicle_runtime</summary>
        internal static VehicleRuntimeModel ToRow(string siteId, VehicleSnapshot s, DateTime now, SiteMap? map)
        {
            var rec = s.StateRecord;
            var job = s.Route?.Job;
            var rs = s.RouteState;
            var cmd = s.Command;
            var rp = s.RequestProgress;
            var ob = s.OrderBasis;
            var geo = new CellGeo(map, s.LastConfirmed.Layer);
            return new VehicleRuntimeModel
            {
                site_id = siteId,
                rms_id = s.RmsId,
                model_id = s.ModelId,
                model_version = s.ModelVersion,
                timing_multiplier = s.TimingMultiplier,
                vehicle_state = s.State.ToString(),
                state_before_freeze = s.StateBeforeFreeze.ToString(),
                vehicle_life = rec?.Life.ToString(),
                state_cause = rec?.Cause.ToString(),
                state_since_utc = rec?.SinceUtc,
                state_detail = rec?.Reason,
                state_operator = rec?.Operator,
                online_since_utc = rec?.OnlineSinceUtc,
                online = rec?.Online ?? false,
                height_state = (byte)s.Height,
                load_state = (byte)s.Load,
                last_layer = s.LastConfirmed.Layer,
                last_cell_idx = geo.Local(s.LastConfirmed.CellIdx),
                last_axis = (byte)s.LastConfirmed.Axis,
                last_confirmed_at_utc = s.LastConfirmedAtUtc,
                current_route_id = s.Route?.RouteId,
                confirmed_route_id = s.Confirmed?.RouteId,
                granted_route_id = s.Granted?.RouteId,
                confirmed_step = s.Confirmed?.Step ?? -1,
                granted_step = s.Granted?.Step ?? -1,
                route_status = rs?.Status.ToString(),
                route_state_route_id = rs?.RouteId,
                route_state_cause = rs?.Cause.ToString(),
                route_state_intent = rs?.Intent?.ToString(),
                route_cancel_mode = rs?.CancelMode?.ToString(),
                route_state_since_utc = rs?.SinceUtc,
                route_state_detail = rs?.Detail,
                draining = s.ClosingRouteId != null,
                cancel_requested = rs?.CancelMode != null,
                completion_seen = s.CompletionSeen,
                dispatch_state = cmd?.Status.ToString() ?? "None",
                commit_version = s.CommitVersion,
                dispatch_command_id = cmd?.CommandId,
                dispatch_route_id = cmd?.RouteId,
                dispatch_commit_version = cmd?.CommitVersion,
                residual_route_id = s.Residual?.Route.RouteId,
                residual_confirmed = s.Residual?.ConfirmedStep,
                residual_granted = s.Residual?.GrantedStep,
                tail_cells_json = CellsJson(geo, s.TailCells),
                extra_cells_json = CellsJson(geo, s.ExtraCells),
                priority = job?.Key.Priority ?? 0,
                order_time_utc = job?.Key.OrderTimeUtc,
                job_id = job?.JobId,
                active_request_id = job?.RequestId,
                claim_version = job?.ClaimVersion,
                req_request_id = rp?.RequestId,
                req_goal_layer = rp == null ? null : geo.Layer(rp.GoalCell),
                req_goal_cell_idx = rp == null ? null : geo.Local(rp.GoalCell),
                req_best_distance = rp?.BestDistance,
                req_no_progress = rp?.NoProgressRecoveries,
                req_recovery_since_utc = rp?.RecoverySinceUtc,
                req_exhausted = rp?.Exhausted,
                last_ended_request_id = s.LastEndedRequestId,
                last_ended_outcome = s.LastEndedOutcome?.ToString(),
                last_completed_request_id = s.LastCompletedRequestId,
                device_session_id = ob?.Epoch?.ToString(),
                last_seq = ob?.Seq,
                last_device_utc = ob?.DeviceUtc,
                generation = s.Generation,
                version = s.Version,
                last_operation_id = s.LastOperationId,
                updated_at_utc = now,
            };
        }

        /// <summary>vehicle_runtime + 引用的路线 + Active 意图 → 整行快照</summary>
        internal static VehicleSnapshot FromRow(
            VehicleRuntimeModel r,
            IReadOnlyDictionary<string, Route> routes,
            PendingRecord? pending,
            ContinuationRecord? continuation,
            SiteMap? map)
        {
            var geo = new CellGeo(map, r.last_layer);
            Route? Ref(string? id) => id == null ? null
                : routes.TryGetValue(id, out var x) ? x
                : throw new InvalidOperationException($"车{r.rms_id} 引用的路线 {id} 在 route 表里不存在，拒绝加载（不按缺失路线少占）");
            var route = Ref(r.current_route_id);
            VehicleStateRecord? rec = r.vehicle_life == null ? null
                : new VehicleStateRecord(
                    Parse<VehicleState>(r.vehicle_state),
                    Parse<VehicleLife>(r.vehicle_life),
                    r.online,
                    Parse<VehicleStateCause>(r.state_cause!),
                    Utc(r.state_since_utc ?? default),
                    r.state_detail ?? "",
                    Array.Empty<string>(),
                    Utc(r.online_since_utc),
                    r.state_operator);
            RouteStateRecord? rs = r.route_status == null ? null
                : new RouteStateRecord(
                    r.route_state_route_id!,
                    Parse<RouteStatus>(r.route_status),
                    Parse<RouteStateCause>(r.route_state_cause!),
                    ParseOrNull<RouteStatus>(r.route_state_intent),
                    ParseOrNull<CancelMode>(r.route_cancel_mode),
                    Utc(r.route_state_since_utc ?? default),
                    r.route_state_detail ?? "");
            DispatchCommandRecord? cmd = r.dispatch_state == "None" ? null
                : new DispatchCommandRecord(r.dispatch_command_id!, r.dispatch_route_id!, r.dispatch_commit_version ?? 0, Parse<DispatchStatus>(r.dispatch_state));
            RequestProgressRecord? rp = r.req_request_id == null ? null
                : new RequestProgressRecord(
                    r.req_request_id,
                    geo.Global(r.req_goal_layer ?? r.last_layer, r.req_goal_cell_idx ?? 0),
                    r.req_best_distance ?? 0,
                    r.req_no_progress ?? 0,
                    Utc(r.req_recovery_since_utc),
                    r.req_exhausted ?? false);
            ResidualRecord? residual = r.residual_route_id == null ? null
                : new ResidualRecord(Ref(r.residual_route_id)!, r.residual_confirmed ?? 0, r.residual_granted ?? 0);
            var pose = new Pose(r.last_layer, geo.Global(r.last_layer, r.last_cell_idx), (TravelAxis)r.last_axis);
            var basis = new PositionOrderKey(r.device_session_id == null ? null : int.Parse(r.device_session_id), r.last_seq, Utc(r.last_device_utc));
            return new VehicleSnapshot(
                r.rms_id,
                r.model_id,
                r.timing_multiplier,
                Parse<VehicleState>(r.vehicle_state),
                pose,
                route,
                r.granted_route_id == null ? null : new StepMark(r.granted_route_id, r.granted_step),
                r.confirmed_route_id == null ? null : new StepMark(r.confirmed_route_id, r.confirmed_step),
                residual,
                ParseCells(r.extra_cells_json, geo, $"车{r.rms_id} 附加冻结格"),
                ParseCells(r.tail_cells_json, geo, $"车{r.rms_id} 车尾格"),
                continuation,
                r.version,
                pending,
                rp,
                cmd,
                r.commit_version,
                (HeightState)r.height_state,
                (LoadState)r.load_state,
                rec,
                ClosingRouteId: r.draining ? r.current_route_id : null,
                OrderBasis: basis,
                RouteState: rs,
                LastEndedRequestId: r.last_ended_request_id,
                LastEndedOutcome: ParseOrNull<RequestOutcome>(r.last_ended_outcome),
                LastCompletedRequestId: r.last_completed_request_id,
                ModelVersion: r.model_version,
                StateBeforeFreeze: Parse<VehicleState>(r.state_before_freeze),
                CompletionSeen: r.completion_seen,
                LastConfirmedAtUtc: Utc(r.last_confirmed_at_utc),
                LastOperationId: r.last_operation_id,
                Generation: r.generation);
        }

        // ==================== route / route_step ====================

        internal static RouteModel ToRouteRow(
            string siteId,
            long buildId,
            long configVersion,
            VehicleSnapshot s,
            Route r,
            IReadOnlyList<RouteStepModel> steps,
            DateTime now,
            SiteMap? map)
        {
            var job = r.Job;
            var last = r.Poses[r.LastStep];
            int goalCell = r.Purpose == RoutePurpose.TemporaryEvasion && s.Continuation is { } c && c.TempRouteId == r.RouteId ? c.GoalCell : last.CellIdx;
            var geo = new CellGeo(map, last.Layer);
            return new RouteModel
            {
                site_id = siteId,
                route_id = r.RouteId,
                rms_id = s.RmsId,
                build_id = buildId,
                config_version = configVersion,
                model_id = s.ModelId,
                model_version = s.ModelVersion,
                request_id = job?.RequestId,
                job_id = job?.JobId,
                claim_version = job?.ClaimVersion,
                job_key_version = job?.Version,
                purpose = r.Purpose.ToString(),
                abortable = false,
                priority = job?.Key.Priority ?? 0,
                order_time_utc = job?.Key.OrderTimeUtc ?? now,
                first_submitted_at_utc = job?.Key.OrderTimeUtc ?? now,
                last_step = r.LastStep,
                total_duration_seconds = r.TotalDuration,
                total_cost = r.TotalCost,
                original_goal_layer = geo.Layer(goalCell),
                original_goal_cell_idx = geo.Local(goalCell),
                commit_version = r.CommitVersion,
                continuation_id = r.ContinuationId,
                payload_hash = Sha256(JsonSerializer.Serialize(steps.Select(x => new
                {
                    step = x.step,
                    layer = x.layer,
                    cell_idx = x.cell_idx,
                    axis = x.axis,
                    move_kind = x.move_kind,
                    from_axis = x.from_axis,
                    to_axis = x.to_axis,
                    from_height = x.from_height,
                    to_height = x.to_height,
                    from_load = x.from_load,
                    to_load = x.to_load,
                    stop_at_end = x.stop_at_end,
                    legal_stop = x.legal_stop,
                    footprint_json = x.footprint_json,
                    resource_needs_json = x.resource_needs_json,
                    fixed_sec = x.fixed_sec,
                }))),
                created_at_utc = now,
            };
        }

        internal static List<RouteStepModel> ToStepRows(string siteId, Route r, SiteMap? map)
        {
            var rows = new List<RouteStepModel>(r.Poses.Count);
            for (int s = 0; s < r.Poses.Count; s++)
            {
                var p = r.Poses[s];
                var a = s < r.Actions.Count ? r.Actions[s] : null;
                var geo = new CellGeo(map, p.Layer);
                rows.Add(new RouteStepModel
                {
                    site_id = siteId,
                    route_id = r.RouteId,
                    step = s,
                    layer = p.Layer,
                    cell_idx = geo.Local(p.CellIdx),
                    axis = (byte)p.Axis,
                    move_kind = a == null ? null : (byte)a.Kind,
                    from_axis = a?.FromAxis is TravelAxis fa ? (byte)fa : null,
                    to_axis = a?.ToAxis is TravelAxis ta ? (byte)ta : null,
                    from_height = a?.FromHeight is HeightState fh ? (byte)fh : null,
                    to_height = a?.ToHeight is HeightState th ? (byte)th : null,
                    from_load = a?.FromLoad is LoadState fl ? (byte)fl : null,
                    to_load = a?.ToLoad is LoadState tl ? (byte)tl : null,
                    stop_at_end = a?.StopAtEnd ?? false,
                    legal_stop = r.LegalStops is { } ls && s < ls.Count && ls[s],
                    footprint_json = r.Footprints is { } fp && s < fp.Count ? CellsJson(geo, fp[s]) : "[]",
                    resource_needs_json = JsonSerializer.Serialize(r.Needs.Where(n => n.Step == s).Select(n => new
                    {
                        kind = (int)n.Resource.Kind,
                        layer = n.Resource.Layer,
                        resource_id = n.Resource.Kind == ResourceKind.Cell ? new CellGeo(map, n.Resource.Layer).Local(n.Resource.CellIdx) : n.Resource.Id,
                    })),
                    fixed_sec = a?.FixedSec,
                });
            }
            return rows;
        }

        internal static Route FromRouteRows(RouteModel r, IReadOnlyList<RouteStepModel> steps, SiteMap? map)
        {
            var ordered = steps.OrderBy(x => x.step).ToList();
            if (ordered.Count != r.last_step + 1 || ordered.Where((x, i) => x.step != i).Any())
                throw new InvalidOperationException($"路线 {r.route_id} 的步序不连续（应为 0..{r.last_step}），拒绝加载");
            CellGeo Geo(int layer) => new(map, layer);
            var poses = ordered.Select(x => new Pose(x.layer, Geo(x.layer).Global(x.layer, x.cell_idx), (TravelAxis)x.axis)).ToList();
            var actions = ordered.Select(x => x.move_kind == null ? null : new MoveAction(
                (MoveKind)x.move_kind.Value,
                x.from_axis is byte fa ? (TravelAxis)fa : null,
                x.to_axis is byte ta ? (TravelAxis)ta : null,
                x.from_height is byte fh ? (HeightState)fh : null,
                x.to_height is byte th ? (HeightState)th : null,
                x.from_load is byte fl ? (LoadState)fl : null,
                x.to_load is byte tl ? (LoadState)tl : null,
                x.stop_at_end,
                x.fixed_sec)).ToList();
            var needs = new List<ResourceNeed>();
            var footprints = new List<IReadOnlyList<int>>();
            foreach (var x in ordered)
            {
                using (var doc = JsonDocument.Parse(x.resource_needs_json))
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        var kind = (ResourceKind)e.GetProperty("kind").GetInt32();
                        int layer = e.GetProperty("layer").GetInt32(), rid = e.GetProperty("resource_id").GetInt32();
                        needs.Add(new ResourceNeed(x.step, kind == ResourceKind.Cell ? Resource.Cell(layer, Geo(layer).Global(layer, rid)) : new Resource(kind, layer, -1, rid)));
                    }
                footprints.Add(ParseCells(x.footprint_json, Geo(x.layer), $"路线 {r.route_id} 第 {x.step} 步占格"));
            }
            JobContext? job = r.job_key_version == null ? null
                : new JobContext(r.job_id, new OrderKey(r.priority, Utc(r.order_time_utc), r.rms_id), r.job_key_version.Value, r.request_id, r.claim_version);
            return new Route(
                r.route_id,
                poses,
                actions,
                new List<CellWindow>(),
                needs,
                r.total_duration_seconds,
                r.total_cost,
                true,
                LegalStops: ordered.Select(x => x.legal_stop).ToList(),
                Job: job,
                Purpose: Parse<RoutePurpose>(r.purpose),
                CommitVersion: r.commit_version,
                ContinuationId: r.continuation_id,
                Footprints: footprints.All(f => f.Count == 0) ? null : footprints);
        }

        // ==================== vehicle_intent ====================

        internal const string PendingKind = "Pending";
        internal const string ContinuationKind = "Continuation";

        internal static VehicleIntentModel ToIntentRow(string siteId, int rmsId, CellGeo geo, PendingRecord p) => new VehicleIntentModel()
        {
            state = "",   // 原行模型默认值（合并两层映射时保留）
            site_id = siteId,
            rms_id = rmsId,
            intent_kind = PendingKind,
            goal_layer = geo.Layer(p.GoalCell),
            goal_cell_idx = geo.Local(p.GoalCell),
            goal_axis = null,
            priority = p.Job.Key.Priority,
            order_time_utc = p.Job.Key.OrderTimeUtc,
            job_id = p.Job.JobId,
            request_id = p.Job.RequestId,
            claim_version = p.Job.ClaimVersion,
            job_key_version = p.Job.Version,
            temp_route_id = null,
            reason = p.LastReason.ToString(),
            purpose = p.Purpose.ToString(),
            timer_retries = p.TimerRetries,
            manual_required = p.ManualRequired,
            continuation_id = null,
            eligible_since_utc = null,
            accepted_at_utc = p.AcceptedUtc,
            submitted_at_utc = p.AcceptedUtc ?? p.Job.Key.OrderTimeUtc,
            queue_deadline_utc = null,
        };

        internal static VehicleIntentModel ToIntentRow(string siteId, int rmsId, CellGeo geo, ContinuationRecord c) => new VehicleIntentModel()
        {
            state = "",   // 原行模型默认值（合并两层映射时保留）
            site_id = siteId,
            rms_id = rmsId,
            intent_kind = ContinuationKind,
            goal_layer = geo.Layer(c.GoalCell),
            goal_cell_idx = geo.Local(c.GoalCell),
            goal_axis = null,
            priority = c.Job.Key.Priority,
            order_time_utc = c.Job.Key.OrderTimeUtc,
            job_id = c.Job.JobId,
            request_id = c.Job.RequestId,
            claim_version = c.Job.ClaimVersion,
            job_key_version = c.Job.Version,
            temp_route_id = c.TempRouteId,
            reason = null,
            purpose = null,
            timer_retries = 0,
            manual_required = c.ManualRequired,
            continuation_id = c.ContinuationId,
            eligible_since_utc = c.EligibleSinceUtc,
            accepted_at_utc = null,
            submitted_at_utc = c.Job.Key.OrderTimeUtc,
            queue_deadline_utc = c.TripDeadlineUtc,
        };

        internal static bool SameIntent(VehicleIntentModel a, VehicleIntentModel b) =>
            a.goal_layer == b.goal_layer && a.goal_cell_idx == b.goal_cell_idx && a.priority == b.priority && Ms(a.order_time_utc) == Ms(b.order_time_utc)
            && a.job_id == b.job_id && a.request_id == b.request_id && a.claim_version == b.claim_version && a.job_key_version == b.job_key_version
            && a.temp_route_id == b.temp_route_id && a.reason == b.reason && a.purpose == b.purpose && a.timer_retries == b.timer_retries
            && a.manual_required == b.manual_required && a.continuation_id == b.continuation_id && Ms(a.eligible_since_utc) == Ms(b.eligible_since_utc)
            && Ms(a.accepted_at_utc) == Ms(b.accepted_at_utc) && Ms(a.queue_deadline_utc) == Ms(b.queue_deadline_utc);

        private static long Ms(DateTime d) => d.Ticks / TimeSpan.TicksPerMillisecond;
        private static long? Ms(DateTime? d) => d is DateTime x ? Ms(x) : null;

        internal static PendingRecord ToPending(VehicleIntentModel x, SiteMap? map) => new(
            new CellGeo(map, x.goal_layer).Global(x.goal_layer, x.goal_cell_idx),
            new JobContext(x.job_id, new OrderKey(x.priority, Utc(x.order_time_utc), x.rms_id), x.job_key_version, x.request_id, x.claim_version),
            Parse<RouteFailReason>(x.reason!),
            Utc(x.accepted_at_utc),
            x.timer_retries,
            x.manual_required,
            x.purpose == null ? RoutePurpose.BusinessMove : Parse<RoutePurpose>(x.purpose));

        internal static ContinuationRecord ToContinuation(VehicleIntentModel x, SiteMap? map) => new(
            new CellGeo(map, x.goal_layer).Global(x.goal_layer, x.goal_cell_idx),
            new JobContext(x.job_id, new OrderKey(x.priority, Utc(x.order_time_utc), x.rms_id), x.job_key_version, x.request_id, x.claim_version),
            x.temp_route_id!,
            x.continuation_id,
            Utc(x.queue_deadline_utc),
            Utc(x.eligible_since_utc),
            x.manual_required);

        // ==================== lease ====================

        internal static LeaseModel ToLeaseRow(string siteId, long buildId, Lease l, DateTime now, SiteMap? map) => new LeaseModel()
        {
            lease_id = l.LeaseId,
            site_id = siteId,
            build_id = buildId,
            layer = l.Resource.Layer,
            resource_kind = (byte)l.Resource.Kind,
            resource_id = l.Resource.Kind == ResourceKind.Cell ? new CellGeo(map, l.Resource.Layer).Local(l.Resource.CellIdx) : l.Resource.Id,
            owner_rms = l.OwnerRmsId,
            direction_mask = (byte)l.Direction,
            status = (byte)l.Status,
            acquired_at_utc = l.AcquiredAtUtc,
            released_at_utc = l.Status == LeaseStatus.Released ? now : null,
            reason = l.Reason ?? "",
            release_reason = l.Status == LeaseStatus.Released ? l.Reason : null,
            release_op_id = null,
            route_id = l.RouteId,
            step = l.Step,
            version = 1,
            updated_at_utc = now,
        };

        internal static Lease FromLeaseRow(LeaseModel x, SiteMap? map)
        {
            var kind = (ResourceKind)x.resource_kind;
            var res = kind == ResourceKind.Cell
                ? Resource.Cell(x.layer, new CellGeo(map, x.layer).Global(x.layer, x.resource_id))
                : new Resource(kind, x.layer, -1, x.resource_id);
            return new Lease(
                x.lease_id,
                res,
                x.owner_rms,
                (DirectionMask)x.direction_mask,
                (LeaseStatus)x.status,
                Utc(x.acquired_at_utc),
                x.reason ?? "",
                x.route_id,
                x.step);
        }

        // ==================== shk：【P0-A】移动请求账本 + 认领关闭 fence ====================

        private static string? Clip(string? s, int max) => s is { Length: > 0 } && s.Length > max ? s[..max] : s;

        /// <summary>
        /// shk：【P0-A】账本行 → 表行：完整记录序列化进 payload_json（加载时据此无损还原），其余列只用于查询与审计；
        /// shk：goal_layer 用地图求层号（Map 为空 = 单层恒等，层号记 0）；payload_hash 把 64 位十六进制转成 32 字节，空 / 非法写 32 个零字节
        /// </summary>
        internal static MoveRequestModel ToMoveRequestRow(string siteId, MoveRequestRecord r, SiteMap? map)
        {
            byte[] hash = new byte[32];
            if (r.Admission.PayloadHash is { Length: 64 } hex)
            {
                try { hash = Convert.FromHexString(hex); } catch (FormatException) { hash = new byte[32]; }
            }
            return new MoveRequestModel
            {
                site_id = siteId,
                request_id = r.RequestId,
                job_id = r.JobId,
                claim_version = r.ClaimVersion,
                segment = r.Admission.Segment,
                rms_id = r.RmsId,
                purpose = r.Admission.Authority.ToString(),
                abortable = true,
                goal_layer = map != null && r.GoalCell >= 0 && r.GoalCell < map.Cells.Count ? map.LayerOf(r.GoalCell) : 0,   // shk：【P0-A】越界目标格（准入前就被拒的请求）不抛异常
                goal_cell_idx = r.GoalCell,
                goal_axis = null,
                priority = r.Priority,
                order_time_utc = r.OrderTimeUtc ?? r.SubmittedUtc,
                expected_build_id = r.Admission.ExpectedBuildId ?? 0,
                expected_config_version = r.Admission.ExpectedConfigVersion ?? 0,
                expected_vehicle_generation = r.Admission.ExpectedVehicleBasis ?? 0,
                remaining_intent_json = "null",
                payload_json = JsonSerializer.Serialize(r),
                payload_hash = hash,
                state = r.State.ToString(),
                reject_reason = Clip(r.Reason, 400),
                current_route_id = r.RouteId,
                submitted_at_utc = r.SubmittedUtc,
                queue_deadline_utc = null,
                version = r.Version,
                updated_at_utc = r.UpdatedUtc,
                outcome = r.Outcome?.ToString(),
                cancel_requested = r.CancelRequested,
                detail = Clip(r.Detail, 400),
            };
        }

        /// <summary>shk：【P0-A】表行 → 账本行：只信 payload_json；库里的 version 列与记录里不一致时以列为准（列是版本条件写的依据）</summary>
        internal static MoveRequestRecord FromMoveRequestRow(MoveRequestModel x)
        {
            var r = JsonSerializer.Deserialize<MoveRequestRecord>(x.payload_json)
                ?? throw new InvalidOperationException($"移动请求 {x.request_id} 的 payload_json 无法还原");
            return r.Version == x.version ? r : r with { Version = x.version };
        }

        internal static ClaimFenceModel ToClaimFenceRow(string siteId, ClaimFenceRecord f) => new()
        {
            site_id = siteId,
            job_id = f.JobId,
            claim_version = f.ClaimVersion,
            closed_at_utc = f.ClosedUtc,
        };

        internal static ClaimFenceRecord FromClaimFenceRow(ClaimFenceModel x) => new(x.job_id, x.claim_version, Utc(x.closed_at_utc));
    }
}
