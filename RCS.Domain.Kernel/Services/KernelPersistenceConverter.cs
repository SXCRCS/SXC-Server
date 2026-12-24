using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 表行和内核对象互相换算。表里的格号是“层 + 本层格号”，内核里是全局格号。
    /// JSON 字段名和摘要算法不能改：库里已有的数据要能读回，同号重发要能对上。
    /// </summary>
    internal static class KernelPersistenceConverter
    {
        // ==================== 通用 ====================

        internal static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
        internal static DateTime? Utc(DateTime? d) => d is DateTime x ? Utc(x) : null;

        internal static T Parse<T>(string s) where T : struct, Enum => Enum.Parse<T>(s);
        internal static T? ParseOrNull<T>(string? s) where T : struct, Enum => string.IsNullOrEmpty(s) ? null : Enum.Parse<T>(s);

        internal static byte[] Sha256(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));

        // 没有地图时格号不换算，层用给定的 fallback
        internal static int LayerOf(SiteMap? map, int cell, int fallback) => map?.LayerOf(cell) ?? fallback;
        internal static int Local(this SiteMap? map, int cell) => map?.LocalOf(cell) ?? cell;
        internal static int Global(this SiteMap? map, int layer, int local) => map?.GlobalOf(layer, local) ?? local;

        /// <summary>资源在表里的编号：格子记本层格号，其他资源记自己的编号</summary>
        private static int ResourceId(SiteMap? map, Resource r) => r.Kind == ResourceKind.Cell ? map.Local(r.CellIdx) : r.Id;

        private static Resource ToResource(SiteMap? map, ResourceKind kind, int layer, int id) =>
            kind == ResourceKind.Cell ? Resource.Cell(layer, map.Global(layer, id)) : new Resource(kind, layer, -1, id);

        /// <summary>格集合 → [{"layer":L,"cell_idx":本层格号}]；空为 []</summary>
        internal static string CellsJson(SiteMap? map, int layer, IEnumerable<int> cells) =>
            JsonSerializer.Serialize(cells.Select(c => new { layer = LayerOf(map, c, layer), cell_idx = map.Local(c) }));

        /// <summary>[{"layer":L,"cell_idx":c}] → 全局格号列表；层不在地图上（没有地图时不是 onlyLayer）就拒绝</summary>
        internal static List<int> ParseCells(string json, SiteMap? map, int onlyLayer, string what)
        {
            var list = new List<int>();
            using var doc = JsonDocument.Parse(string.IsNullOrEmpty(json) ? "[]" : json);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                int layer = e.GetProperty("layer").GetInt32();
                if (!(map?.HasLayer(layer) ?? layer == onlyLayer))
                    throw new InvalidOperationException($"{what} 的层 {layer} 不是地图上的合法层，拒绝加载");
                list.Add(map.Global(layer, e.GetProperty("cell_idx").GetInt32()));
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
            int at = s.LastConfirmed.Layer;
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
                last_layer = at,
                last_cell_idx = map.Local(s.LastConfirmed.CellIdx),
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
                tail_cells_json = CellsJson(map, at, s.TailCells),
                extra_cells_json = CellsJson(map, at, s.ExtraCells),
                priority = job?.Key.Priority ?? 0,
                order_time_utc = job?.Key.OrderTimeUtc,
                job_id = job?.JobId,
                active_request_id = job?.RequestId,
                claim_version = job?.ClaimVersion,
                req_request_id = rp?.RequestId,
                req_goal_layer = rp == null ? null : LayerOf(map, rp.GoalCell, at),
                req_goal_cell_idx = rp == null ? null : map.Local(rp.GoalCell),
                req_best_distance = rp?.BestDistance,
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
                    map.Global(r.req_goal_layer ?? r.last_layer, r.req_goal_cell_idx ?? 0),
                    r.req_best_distance ?? 0,
                    r.req_exhausted ?? false);
            ResidualRecord? residual = r.residual_route_id == null ? null
                : new ResidualRecord(Ref(r.residual_route_id)!, r.residual_confirmed ?? 0, r.residual_granted ?? 0);
            var pose = new Pose(r.last_layer, map.Global(r.last_layer, r.last_cell_idx), (TravelAxis)r.last_axis);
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
                ParseCells(r.extra_cells_json, map, r.last_layer, $"车{r.rms_id} 附加冻结格"),
                ParseCells(r.tail_cells_json, map, r.last_layer, $"车{r.rms_id} 车尾格"),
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
                original_goal_layer = LayerOf(map, goalCell, last.Layer),
                original_goal_cell_idx = map.Local(goalCell),
                commit_version = r.CommitVersion,
                continuation_id = r.ContinuationId,
                payload_hash = Sha256(JsonSerializer.Serialize(steps.Select(x => new
                {
                    x.step,
                    x.layer,
                    x.cell_idx,
                    x.axis,
                    x.move_kind,
                    x.from_axis,
                    x.to_axis,
                    x.from_height,
                    x.to_height,
                    x.from_load,
                    x.to_load,
                    x.stop_at_end,
                    x.legal_stop,
                    x.footprint_json,
                    x.resource_needs_json,
                    x.fixed_sec,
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
                rows.Add(new RouteStepModel
                {
                    site_id = siteId,
                    route_id = r.RouteId,
                    step = s,
                    layer = p.Layer,
                    cell_idx = map.Local(p.CellIdx),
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
                    footprint_json = r.Footprints is { } fp && s < fp.Count ? CellsJson(map, p.Layer, fp[s]) : "[]",
                    resource_needs_json = JsonSerializer.Serialize(r.Needs.Where(n => n.Step == s).Select(n => new
                    {
                        kind = (int)n.Resource.Kind,
                        layer = n.Resource.Layer,
                        resource_id = ResourceId(map, n.Resource),
                    })),
                    fixed_sec = a?.FixedSec,
                });
            }
            return rows;
        }

        internal static Route FromRouteRows(RouteModel r, IEnumerable<RouteStepModel> steps, SiteMap? map)
        {
            var ordered = steps.OrderBy(x => x.step).ToList();
            if (ordered.Count != r.last_step + 1 || ordered.Where((x, i) => x.step != i).Any())
                throw new InvalidOperationException($"路线 {r.route_id} 的步序不连续（应为 0..{r.last_step}），拒绝加载");
            var poses = ordered.Select(x => new Pose(x.layer, map.Global(x.layer, x.cell_idx), (TravelAxis)x.axis)).ToList();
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
                        needs.Add(new ResourceNeed(x.step, ToResource(map, kind, e.GetProperty("layer").GetInt32(), e.GetProperty("resource_id").GetInt32())));
                    }
                footprints.Add(ParseCells(x.footprint_json, map, x.layer, $"路线 {r.route_id} 第 {x.step} 步占格"));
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

        internal static VehicleIntentModel ToIntentRow(string siteId, VehicleSnapshot s, PendingRecord p, SiteMap? map)
        {
            var row = IntentRow(siteId, s, PendingKind, p.GoalCell, p.Job, map);
            row.reason = p.LastReason.ToString();
            row.purpose = p.Purpose.ToString();
            row.timer_retries = p.TimerRetries;
            row.manual_required = p.ManualRequired;
            row.accepted_at_utc = p.AcceptedUtc;
            row.submitted_at_utc = p.AcceptedUtc ?? p.Job.Key.OrderTimeUtc;
            return row;
        }

        internal static VehicleIntentModel ToIntentRow(string siteId, VehicleSnapshot s, ContinuationRecord c, SiteMap? map)
        {
            var row = IntentRow(siteId, s, ContinuationKind, c.GoalCell, c.Job, map);
            row.temp_route_id = c.TempRouteId;
            row.manual_required = c.ManualRequired;
            row.continuation_id = c.ContinuationId;
            row.submitted_at_utc = c.Job.Key.OrderTimeUtc;
            return row;
        }

        /// <summary>两种意图共有的列；意图号、状态、版本在写库时才定</summary>
        private static VehicleIntentModel IntentRow(string siteId, VehicleSnapshot s, string kind, int goalCell, JobContext job, SiteMap? map) => new()
        {
            state = "",
            site_id = siteId,
            rms_id = s.RmsId,
            intent_kind = kind,
            goal_layer = LayerOf(map, goalCell, s.LastConfirmed.Layer),
            goal_cell_idx = map.Local(goalCell),
            priority = job.Key.Priority,
            order_time_utc = job.Key.OrderTimeUtc,
            job_id = job.JobId,
            request_id = job.RequestId,
            claim_version = job.ClaimVersion,
            job_key_version = job.Version,
        };

        internal static bool SameIntent(VehicleIntentModel a, VehicleIntentModel b) =>
            a.goal_layer == b.goal_layer && a.goal_cell_idx == b.goal_cell_idx && a.priority == b.priority && Ms(a.order_time_utc) == Ms(b.order_time_utc)
            && a.job_id == b.job_id && a.request_id == b.request_id && a.claim_version == b.claim_version && a.job_key_version == b.job_key_version
            && a.temp_route_id == b.temp_route_id && a.reason == b.reason && a.purpose == b.purpose && a.timer_retries == b.timer_retries
            && a.manual_required == b.manual_required && a.continuation_id == b.continuation_id && Ms(a.eligible_since_utc) == Ms(b.eligible_since_utc)
            && Ms(a.accepted_at_utc) == Ms(b.accepted_at_utc) && Ms(a.queue_deadline_utc) == Ms(b.queue_deadline_utc);

        private static long Ms(DateTime d) => d.Ticks / TimeSpan.TicksPerMillisecond;
        private static long? Ms(DateTime? d) => d is DateTime x ? Ms(x) : null;

        private static JobContext JobOf(VehicleIntentModel x) =>
            new(x.job_id, new OrderKey(x.priority, Utc(x.order_time_utc), x.rms_id), x.job_key_version, x.request_id, x.claim_version);

        internal static PendingRecord ToPending(VehicleIntentModel x, SiteMap? map) => new(
            map.Global(x.goal_layer, x.goal_cell_idx),
            JobOf(x),
            Parse<RouteFailReason>(x.reason!),
            Utc(x.accepted_at_utc),
            x.timer_retries,
            x.manual_required,
            x.purpose == null ? RoutePurpose.BusinessMove : Parse<RoutePurpose>(x.purpose));

        internal static ContinuationRecord ToContinuation(VehicleIntentModel x, SiteMap? map) => new(
            map.Global(x.goal_layer, x.goal_cell_idx),
            JobOf(x),
            x.temp_route_id!,
            x.continuation_id,
            x.manual_required);

        // ==================== lease ====================

        internal static LeaseModel ToLeaseRow(string siteId, long buildId, Lease l, DateTime now, SiteMap? map) => new LeaseModel()
        {
            lease_id = l.LeaseId,
            site_id = siteId,
            build_id = buildId,
            layer = l.Resource.Layer,
            resource_kind = (byte)l.Resource.Kind,
            resource_id = ResourceId(map, l.Resource),
            owner_rms = l.OwnerRmsId,
            direction_mask = (byte)l.Direction,
            status = (byte)l.Status,
            acquired_at_utc = l.AcquiredAtUtc,
            released_at_utc = l.Status == LeaseStatus.Released ? now : null,
            reason = l.Reason ?? "",
            release_reason = l.Status == LeaseStatus.Released ? l.Reason : null,
            route_id = l.RouteId,
            step = l.Step,
            version = 1,
            updated_at_utc = now,
        };

        internal static Lease FromLeaseRow(LeaseModel x, SiteMap? map) => new(
            x.lease_id,
            ToResource(map, (ResourceKind)x.resource_kind, x.layer, x.resource_id),
            x.owner_rms,
            (DirectionMask)x.direction_mask,
            (LeaseStatus)x.status,
            Utc(x.acquired_at_utc),
            x.reason ?? "",
            x.route_id,
            x.step);

        // ==================== 移动请求账本、认领关闭记录 ====================

        private static string? Clip(string? s, int max) => s is { Length: > 0 } && s.Length > max ? s[..max] : s;

        /// <summary>
        /// 账本 → 表行：完整记录存在 payload_json，加载只认它；其余列只供查询。
        /// 目标格不在地图上（准入时就拒的请求）层号记 0；摘要不是 64 位十六进制就记 32 个 0 字节。
        /// </summary>
        internal static MoveRequestModel ToMoveRequestRow(string siteId, MoveRequestRecord r, SiteMap? map)
        {
            byte[] hash = new byte[32];
            if (r.Admission.PayloadHash is { Length: 64 } hex)
            {
                try { hash = Convert.FromHexString(hex); } catch (FormatException) { }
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
                goal_layer = map != null && r.GoalCell >= 0 && r.GoalCell < map.Cells.Count ? map.LayerOf(r.GoalCell) : 0,
                goal_cell_idx = r.GoalCell,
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
                version = r.Version,
                updated_at_utc = r.UpdatedUtc,
                outcome = r.Outcome?.ToString(),
                cancel_requested = r.CancelRequested,
                detail = Clip(r.Detail, 400),
            };
        }

        /// <summary>表行 → 账本：版本以 version 列为准，写库时按这一列判断新旧</summary>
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
