using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：调度内核持久化的显式映射（整行快照 ↔ vehicle_runtime、Route ↔ route / route_step、排队 / 续程 ↔ vehicle_intent、Lease ↔ lease）。
    /// shk：按《数据库设计-表结构-v0.5》逐列对照（迁移方案 §2.3.8 第四、五节），不直接序列化运行期对象；不存拍窗 Reservations（D-2）。
    /// shk：JSON 列按固定 schema 显式读写：格 [{"layer":0,"cell_idx":12}]，资源 [{"kind":1,"layer":0,"resource_id":3}]【迁移方案§2.3.8 / v0.4 §3.2 §3.3】
    /// </summary>
    internal static class KernelStoreMapping
    {
        // ==================== 通用 ====================

        /// <summary>shk：库里 DATETIME2 读回为 Unspecified，统一标成 UTC（库里只存 UTC）【v0.4 §1.2】</summary>
        internal static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
        internal static DateTime? Utc(DateTime? d) => d is DateTime x ? Utc(x) : null;

        internal static T Parse<T>(string s) where T : struct, Enum => Enum.Parse<T>(s);
        internal static T? ParseOrNull<T>(string s) where T : struct, Enum => string.IsNullOrEmpty(s) ? null : Enum.Parse<T>(s);

        internal static byte[] Sha256(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));

        /// <summary>
        /// shk：SQL 参数：DateTime / DateTime? 属性一律按 DbType.DateTime2 传——Dapper 默认按旧 datetime 传（精度 3.33 毫秒、不支持 1753 年以前），
        /// shk：会把 .456 舍入成 .457、默认值 0001-01-01 直接溢出（DB- 契约测试发现）。只在内核仓储里转换，不改全局 Dapper 映射，不影响旧代码【迁移方案§2.3.5】
        /// </summary>
        internal static object Args(object o)
        {
            if (o == null || o is Dapper.DynamicParameters || o is System.Collections.IEnumerable and not string) return o;
            var p = new Dapper.DynamicParameters();
            foreach (var pi in o.GetType().GetProperties())
            {
                var t = Nullable.GetUnderlyingType(pi.PropertyType) ?? pi.PropertyType;
                if (t == typeof(DateTime)) p.Add(pi.Name, pi.GetValue(o), System.Data.DbType.DateTime2);
                else p.Add(pi.Name, pi.GetValue(o));
            }
            return p;
        }

        /// <summary>
        /// shk：格号几何：内核全局格号 ↔ 库里 (层, 本层格号)（用户确认 M-2：库里按 v0.4 存本层格号）。Map 为空 = 单层恒等换算
        /// shk：（层取 Fallback、格号不变，即线 B 的行为）【迁移方案§2.3.10】
        /// </summary>
        internal sealed class CellGeo
        {
            private readonly SiteMap _map;
            private readonly int _fallback;
            internal CellGeo(SiteMap map, int fallbackLayer) { _map = map; _fallback = fallbackLayer; }
            internal int Layer(int g) => _map?.LayerOf(g) ?? _fallback;
            internal int Local(int g) => _map?.LocalOf(g) ?? g;
            internal int Global(int layer, int local) => _map == null ? local : _map.GlobalOf(layer, local);
            internal bool Valid(int layer) => _map?.HasLayer(layer) ?? layer == _fallback;
        }

        /// <summary>shk：格集合 → [{"layer":L,"cell_idx":本层格号}]（每格按自己所在层写，换层途中车尾可跨两层）；空为 []【迁移方案§2.3.10】</summary>
        internal static string CellsJson(CellGeo geo, IEnumerable<int> cells) =>
            JsonSerializer.Serialize(cells.Select(c => new { layer = geo.Layer(c), cell_idx = geo.Local(c) }));

        /// <summary>
        /// shk：[{"layer":L,"cell_idx":c}] → 全局格号列表；层不是地图上的合法层就拒绝（v0.4 §3.2：层不合法拒绝启动，不靠钳位修复；
        /// shk：多层后不再要求"等于最后确认位姿的层"）【迁移方案§2.3.10】
        /// </summary>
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

        /// <summary>shk：整行快照 → vehicle_runtime 一行（v0.5 逐列；冗余列 draining / cancel_requested / priority 等同时派生）【迁移方案§2.3.8 第四节】</summary>
        internal static vehicle_runtime ToRow(string siteId, VehicleSnapshot s, DateTime now, SiteMap map)
        {
            var rec = s.StateRecord;
            var job = s.Route?.Job;
            var rs = s.RouteState;
            var cmd = s.Command;
            var rp = s.RequestProgress;
            var ob = s.OrderBasis;
            var geo = new CellGeo(map, s.LastConfirmed.Layer);   // shk：全局格号 → (层, 本层格号)【迁移方案§2.3.10】
            return new vehicle_runtime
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
                req_goal_layer = rp == null ? null : geo.Layer(rp.GoalCell),        // shk：v0.5 补列（Version_002）：原目标所在层【迁移方案§2.3.10】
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

        /// <summary>shk：vehicle_runtime 一行 + 引用的路线 + Active 意图 → 整行快照（拍窗不落库，路线的 Reservations 为空，由内核重建时补永久窗口，D-2）</summary>
        internal static VehicleSnapshot FromRow(vehicle_runtime r, IReadOnlyDictionary<string, Route> routes,
                                                PendingRecord pending, ContinuationRecord continuation, SiteMap map)
        {
            var geo = new CellGeo(map, r.last_layer);   // shk：(层, 本层格号) → 全局格号【迁移方案§2.3.10】
            Route Ref(string id) => id == null ? null
                : routes.TryGetValue(id, out var x) ? x
                : throw new InvalidOperationException($"车{r.rms_id} 引用的路线 {id} 在 route 表里不存在，拒绝加载（不按缺失路线少占）");
            var route = Ref(r.current_route_id);
            VehicleStateRecord rec = r.vehicle_life == null ? null
                : new VehicleStateRecord(Parse<VehicleState>(r.vehicle_state), Parse<VehicleLife>(r.vehicle_life), r.online,
                                         Parse<VehicleStateCause>(r.state_cause), Utc(r.state_since_utc ?? default), r.state_detail ?? "",
                                         Array.Empty<string>(), Utc(r.online_since_utc), r.state_operator);
            RouteStateRecord rs = r.route_status == null ? null
                : new RouteStateRecord(r.route_state_route_id, Parse<RouteStatus>(r.route_status), Parse<RouteStateCause>(r.route_state_cause),
                                       ParseOrNull<RouteStatus>(r.route_state_intent), ParseOrNull<CancelMode>(r.route_cancel_mode),
                                       Utc(r.route_state_since_utc ?? default), r.route_state_detail ?? "");
            DispatchCommandRecord cmd = r.dispatch_state == "None" ? null
                : new DispatchCommandRecord(r.dispatch_command_id, r.dispatch_route_id, r.dispatch_commit_version ?? 0, Parse<DispatchStatus>(r.dispatch_state));
            RequestProgressRecord rp = r.req_request_id == null ? null
                : new RequestProgressRecord(r.req_request_id, geo.Global(r.req_goal_layer ?? r.last_layer, r.req_goal_cell_idx ?? 0), r.req_best_distance ?? 0, r.req_no_progress ?? 0,
                                            Utc(r.req_recovery_since_utc), r.req_exhausted ?? false);
            ResidualRecord residual = r.residual_route_id == null ? null
                : new ResidualRecord(Ref(r.residual_route_id), r.residual_confirmed ?? 0, r.residual_granted ?? 0);
            var pose = new Pose(r.last_layer, geo.Global(r.last_layer, r.last_cell_idx), (TravelAxis)r.last_axis);
            var basis = new PositionOrderKey(r.device_session_id == null ? null : int.Parse(r.device_session_id), r.last_seq, Utc(r.last_device_utc));
            return new VehicleSnapshot(
                r.rms_id, r.model_id, r.timing_multiplier, Parse<VehicleState>(r.vehicle_state), pose, route,
                r.granted_route_id == null ? null : new StepMark(r.granted_route_id, r.granted_step),
                r.confirmed_route_id == null ? null : new StepMark(r.confirmed_route_id, r.confirmed_step),
                residual,
                ParseCells(r.extra_cells_json, geo, $"车{r.rms_id} 附加冻结格"),
                ParseCells(r.tail_cells_json, geo, $"车{r.rms_id} 车尾格"),
                continuation, r.version, pending, rp, cmd, r.commit_version,
                (HeightState)r.height_state, (LoadState)r.load_state, rec,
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

        /// <summary>
        /// shk：路线 → route 一行（v0.5 §3.3）：解释版本取存储配置（线 C 前为 0）；abortable 线 E 前写 0（D-4）；
        /// shk：原目标 = 临时退让路线对应续程的原终点，否则路线终点；payload_hash = 规范化步序内容的 SHA-256
        /// </summary>
        internal static route ToRouteRow(string siteId, long buildId, long configVersion, VehicleSnapshot s, Route r, IReadOnlyList<route_step> steps, DateTime now, SiteMap map)
        {
            var job = r.Job;
            var last = r.Poses[r.LastStep];
            int goalCell = r.Purpose == RoutePurpose.TemporaryEvasion && s.Continuation is { } c && c.TempRouteId == r.RouteId ? c.GoalCell : last.CellIdx;
            var geo = new CellGeo(map, last.Layer);   // shk：原目标按自己所在层写本层格号【迁移方案§2.3.10】
            return new route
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
                    x.step, x.layer, x.cell_idx, x.axis, x.move_kind, x.from_axis, x.to_axis, x.from_height, x.to_height, x.from_load, x.to_load,
                    x.stop_at_end, x.legal_stop, x.footprint_json, x.resource_needs_json, x.fixed_sec,
                }))),
                created_at_utc = now,
            };
        }

        /// <summary>shk：路线 → route_step 各行：步号 = 下标；第 0 步动作列全 NULL；占格 / 资源按显式 JSON schema（Cell 的 resource_id 取格号）【v0.4 §3.3】</summary>
        internal static List<route_step> ToStepRows(string siteId, Route r, SiteMap map)
        {
            var rows = new List<route_step>(r.Poses.Count);
            for (int s = 0; s < r.Poses.Count; s++)
            {
                var p = r.Poses[s];
                var a = s < r.Actions.Count ? r.Actions[s] : null;
                var geo = new CellGeo(map, p.Layer);   // shk：每步按自己所在层写本层格号（换层步前后层不同）【迁移方案§2.3.10】
                rows.Add(new route_step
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
                    fixed_sec = a?.FixedSec,   // shk：v0.5 补列（Version_002）：换层固定耗时【迁移方案§2.3.10】
                });
            }
            return rows;
        }

        /// <summary>shk：route + route_step → 运行期路线（拍窗为空，由内核重建时补永久窗口，D-2；Success = true，提交过的路线都是成功规划）</summary>
        internal static Route FromRouteRows(route r, IReadOnlyList<route_step> steps, SiteMap map)
        {
            var ordered = steps.OrderBy(x => x.step).ToList();
            if (ordered.Count != r.last_step + 1 || ordered.Where((x, i) => x.step != i).Any())
                throw new InvalidOperationException($"路线 {r.route_id} 的步序不连续（应为 0..{r.last_step}），拒绝加载");
            CellGeo Geo(int layer) => new(map, layer);   // shk：(层, 本层格号) → 全局格号【迁移方案§2.3.10】
            var poses = ordered.Select(x => new Pose(x.layer, Geo(x.layer).Global(x.layer, x.cell_idx), (TravelAxis)x.axis)).ToList();
            var actions = ordered.Select(x => x.move_kind == null ? null : new MoveAction(
                (MoveKind)x.move_kind.Value,
                x.from_axis is byte fa ? (TravelAxis)fa : null, x.to_axis is byte ta ? (TravelAxis)ta : null,
                x.from_height is byte fh ? (HeightState)fh : null, x.to_height is byte th ? (HeightState)th : null,
                x.from_load is byte fl ? (LoadState)fl : null, x.to_load is byte tl ? (LoadState)tl : null,
                x.stop_at_end, x.fixed_sec)).ToList();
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
            JobContext job = r.job_key_version == null ? null
                : new JobContext(r.job_id, new OrderKey(r.priority, Utc(r.order_time_utc), r.rms_id), r.job_key_version.Value, r.request_id, r.claim_version);
            return new Route(r.route_id, poses, actions, new List<CellWindow>(), needs, r.total_duration_seconds, r.total_cost, true,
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

        /// <summary>shk：排队请求 → vehicle_intent 一行（v0.5 §3.4 对照：reason = 上次失败原因；submitted = 接受时刻，缺失取定序时间；排队期限由内核按接受时刻算，列为 NULL）</summary>
        internal static vehicle_intent ToIntentRow(string siteId, int rmsId, CellGeo geo, PendingRecord p) => new()
        {
            site_id = siteId, rms_id = rmsId, intent_kind = PendingKind,
            goal_layer = geo.Layer(p.GoalCell), goal_cell_idx = geo.Local(p.GoalCell), goal_axis = null,   // shk：目标按所在层写本层格号【迁移方案§2.3.10】
            priority = p.Job.Key.Priority, order_time_utc = p.Job.Key.OrderTimeUtc,
            job_id = p.Job.JobId, request_id = p.Job.RequestId, claim_version = p.Job.ClaimVersion, job_key_version = p.Job.Version,
            temp_route_id = null, reason = p.LastReason.ToString(), purpose = p.Purpose.ToString(),
            timer_retries = p.TimerRetries, manual_required = p.ManualRequired,
            continuation_id = null, eligible_since_utc = null, accepted_at_utc = p.AcceptedUtc,
            submitted_at_utc = p.AcceptedUtc ?? p.Job.Key.OrderTimeUtc, queue_deadline_utc = null,
        };

        /// <summary>shk：续程 → vehicle_intent 一行（queue_deadline = 临时退让全程期限；submitted = 原作业定序时间）</summary>
        internal static vehicle_intent ToIntentRow(string siteId, int rmsId, CellGeo geo, ContinuationRecord c) => new()
        {
            site_id = siteId, rms_id = rmsId, intent_kind = ContinuationKind,
            goal_layer = geo.Layer(c.GoalCell), goal_cell_idx = geo.Local(c.GoalCell), goal_axis = null,   // shk：目标按所在层写本层格号【迁移方案§2.3.10】
            priority = c.Job.Key.Priority, order_time_utc = c.Job.Key.OrderTimeUtc,
            job_id = c.Job.JobId, request_id = c.Job.RequestId, claim_version = c.Job.ClaimVersion, job_key_version = c.Job.Version,
            temp_route_id = c.TempRouteId, reason = null, purpose = null,
            timer_retries = 0, manual_required = c.ManualRequired,
            continuation_id = c.ContinuationId, eligible_since_utc = c.EligibleSinceUtc, accepted_at_utc = null,
            submitted_at_utc = c.Job.Key.OrderTimeUtc, queue_deadline_utc = c.TripDeadlineUtc,
        };

        /// <summary>shk：意图内容是否相同（只比业务内容，不比 intent_id / state / version / 时间戳；时间按库精度毫秒比）</summary>
        internal static bool SameIntent(vehicle_intent a, vehicle_intent b) =>
            a.goal_layer == b.goal_layer && a.goal_cell_idx == b.goal_cell_idx && a.priority == b.priority && Ms(a.order_time_utc) == Ms(b.order_time_utc)
            && a.job_id == b.job_id && a.request_id == b.request_id && a.claim_version == b.claim_version && a.job_key_version == b.job_key_version
            && a.temp_route_id == b.temp_route_id && a.reason == b.reason && a.purpose == b.purpose && a.timer_retries == b.timer_retries
            && a.manual_required == b.manual_required && a.continuation_id == b.continuation_id && Ms(a.eligible_since_utc) == Ms(b.eligible_since_utc)
            && Ms(a.accepted_at_utc) == Ms(b.accepted_at_utc) && Ms(a.queue_deadline_utc) == Ms(b.queue_deadline_utc);

        private static long Ms(DateTime d) => d.Ticks / TimeSpan.TicksPerMillisecond;
        private static long? Ms(DateTime? d) => d is DateTime x ? Ms(x) : null;

        internal static PendingRecord ToPending(vehicle_intent x, SiteMap map) => new(
            new CellGeo(map, x.goal_layer).Global(x.goal_layer, x.goal_cell_idx),   // shk：(层, 本层格号) → 全局格号【迁移方案§2.3.10】
            new JobContext(x.job_id, new OrderKey(x.priority, Utc(x.order_time_utc), x.rms_id), x.job_key_version, x.request_id, x.claim_version),
            Parse<RouteFailReason>(x.reason),
            Utc(x.accepted_at_utc), x.timer_retries, x.manual_required,
            x.purpose == null ? RoutePurpose.BusinessMove : Parse<RoutePurpose>(x.purpose));

        internal static ContinuationRecord ToContinuation(vehicle_intent x, SiteMap map) => new(
            new CellGeo(map, x.goal_layer).Global(x.goal_layer, x.goal_cell_idx),   // shk：(层, 本层格号) → 全局格号【迁移方案§2.3.10】
            new JobContext(x.job_id, new OrderKey(x.priority, Utc(x.order_time_utc), x.rms_id), x.job_key_version, x.request_id, x.claim_version),
            x.temp_route_id, x.continuation_id, Utc(x.queue_deadline_utc), Utc(x.eligible_since_utc), x.manual_required);

        // ==================== lease ====================

        /// <summary>shk：租约 → lease 一行（layer：Cell 为所在层，其余资源 -1；resource_id：Cell 为格号，其余为资源编码）【v0.5 §3.5】</summary>
        internal static lease ToLeaseRow(string siteId, long buildId, Lease l, DateTime now, SiteMap map) => new()
        {
            lease_id = l.LeaseId, site_id = siteId, build_id = buildId,
            layer = l.Resource.Layer, resource_kind = (byte)l.Resource.Kind,
            // shk：Cell 资源存本层格号（全局 → 本层）【迁移方案§2.3.10】
            resource_id = l.Resource.Kind == ResourceKind.Cell ? new CellGeo(map, l.Resource.Layer).Local(l.Resource.CellIdx) : l.Resource.Id,
            owner_rms = l.OwnerRmsId, direction_mask = (byte)l.Direction, status = (byte)l.Status,
            acquired_at_utc = l.AcquiredAtUtc, released_at_utc = l.Status == LeaseStatus.Released ? now : null,
            reason = l.Reason ?? "", release_reason = l.Status == LeaseStatus.Released ? l.Reason : null, release_op_id = null,
            route_id = l.RouteId, step = l.Step, version = 1, updated_at_utc = now,
        };

        internal static Lease FromLeaseRow(lease x, SiteMap map)
        {
            var kind = (ResourceKind)x.resource_kind;
            // shk：Cell 资源本层格号 → 全局格号【迁移方案§2.3.10】
            var res = kind == ResourceKind.Cell ? Resource.Cell(x.layer, new CellGeo(map, x.layer).Global(x.layer, x.resource_id)) : new Resource(kind, x.layer, -1, x.resource_id);
            return new Lease(x.lease_id, res, x.owner_rms, (DirectionMask)x.direction_mask, (LeaseStatus)x.status, Utc(x.acquired_at_utc), x.reason,
                             x.route_id, x.step);
        }
    }
}
