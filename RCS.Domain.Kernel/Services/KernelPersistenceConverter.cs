using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kean.Domain.Kernel.Services;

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

    /// <summary>整行快照 → VehicleRuntimeRowModel</summary>
    internal static VehicleRuntimeRowModel ToRow(string siteId, VehicleSnapshot s, DateTime now, SiteMap? map)
    {
        var rec = s.StateRecord;
        var job = s.Route?.Job;
        var rs = s.RouteState;
        var cmd = s.Command;
        var rp = s.RequestProgress;
        var ob = s.OrderBasis;
        var geo = new CellGeo(map, s.LastConfirmed.Layer);
        return new VehicleRuntimeRowModel
        {
            SiteId = siteId,
            RmsId = s.RmsId,
            ModelId = s.ModelId,
            ModelVersion = s.ModelVersion,
            TimingMultiplier = s.TimingMultiplier,
            VehicleState = s.State.ToString(),
            StateBeforeFreeze = s.StateBeforeFreeze.ToString(),
            VehicleLife = rec?.Life.ToString(),
            StateCause = rec?.Cause.ToString(),
            StateSinceUtc = rec?.SinceUtc,
            StateDetail = rec?.Reason,
            StateOperator = rec?.Operator,
            OnlineSinceUtc = rec?.OnlineSinceUtc,
            Online = rec?.Online ?? false,
            HeightState = (byte)s.Height,
            LoadState = (byte)s.Load,
            LastLayer = s.LastConfirmed.Layer,
            LastCellIdx = geo.Local(s.LastConfirmed.CellIdx),
            LastAxis = (byte)s.LastConfirmed.Axis,
            LastConfirmedAtUtc = s.LastConfirmedAtUtc,
            CurrentRouteId = s.Route?.RouteId,
            ConfirmedRouteId = s.Confirmed?.RouteId,
            GrantedRouteId = s.Granted?.RouteId,
            ConfirmedStep = s.Confirmed?.Step ?? -1,
            GrantedStep = s.Granted?.Step ?? -1,
            RouteStatus = rs?.Status.ToString(),
            RouteStateRouteId = rs?.RouteId,
            RouteStateCause = rs?.Cause.ToString(),
            RouteStateIntent = rs?.Intent?.ToString(),
            RouteCancelMode = rs?.CancelMode?.ToString(),
            RouteStateSinceUtc = rs?.SinceUtc,
            RouteStateDetail = rs?.Detail,
            Draining = s.ClosingRouteId != null,
            CancelRequested = rs?.CancelMode != null,
            CompletionSeen = s.CompletionSeen,
            DispatchState = cmd?.Status.ToString() ?? "None",
            CommitVersion = s.CommitVersion,
            DispatchCommandId = cmd?.CommandId,
            DispatchRouteId = cmd?.RouteId,
            DispatchCommitVersion = cmd?.CommitVersion,
            ResidualRouteId = s.Residual?.Route.RouteId,
            ResidualConfirmed = s.Residual?.ConfirmedStep,
            ResidualGranted = s.Residual?.GrantedStep,
            TailCellsJson = CellsJson(geo, s.TailCells),
            ExtraCellsJson = CellsJson(geo, s.ExtraCells),
            Priority = job?.Key.Priority ?? 0,
            OrderTimeUtc = job?.Key.OrderTimeUtc,
            JobId = job?.JobId,
            ActiveRequestId = job?.RequestId,
            ClaimVersion = job?.ClaimVersion,
            ReqRequestId = rp?.RequestId,
            ReqGoalLayer = rp == null ? null : geo.Layer(rp.GoalCell),
            ReqGoalCellIdx = rp == null ? null : geo.Local(rp.GoalCell),
            ReqBestDistance = rp?.BestDistance,
            ReqNoProgress = rp?.NoProgressRecoveries,
            ReqRecoverySinceUtc = rp?.RecoverySinceUtc,
            ReqExhausted = rp?.Exhausted,
            LastEndedRequestId = s.LastEndedRequestId,
            LastEndedOutcome = s.LastEndedOutcome?.ToString(),
            LastCompletedRequestId = s.LastCompletedRequestId,
            DeviceSessionId = ob?.Epoch?.ToString(),
            LastSeq = ob?.Seq,
            LastDeviceUtc = ob?.DeviceUtc,
            Generation = s.Generation,
            Version = s.Version,
            LastOperationId = s.LastOperationId,
            UpdatedAtUtc = now,
        };
    }

    /// <summary>VehicleRuntimeRowModel + 引用的路线 + Active 意图 → 整行快照</summary>
    internal static VehicleSnapshot FromRow(
        VehicleRuntimeRowModel r,
        IReadOnlyDictionary<string, Route> routes,
        PendingRecord? pending,
        ContinuationRecord? continuation,
        SiteMap? map)
    {
        var geo = new CellGeo(map, r.LastLayer);
        Route? Ref(string? id) => id == null ? null
            : routes.TryGetValue(id, out var x) ? x
            : throw new InvalidOperationException($"车{r.RmsId} 引用的路线 {id} 在 route 表里不存在，拒绝加载（不按缺失路线少占）");
        var route = Ref(r.CurrentRouteId);
        VehicleStateRecord? rec = r.VehicleLife == null ? null
            : new VehicleStateRecord(
                Parse<VehicleState>(r.VehicleState),
                Parse<VehicleLife>(r.VehicleLife),
                r.Online,
                Parse<VehicleStateCause>(r.StateCause!),
                Utc(r.StateSinceUtc ?? default),
                r.StateDetail ?? "",
                Array.Empty<string>(),
                Utc(r.OnlineSinceUtc),
                r.StateOperator);
        RouteStateRecord? rs = r.RouteStatus == null ? null
            : new RouteStateRecord(
                r.RouteStateRouteId!,
                Parse<RouteStatus>(r.RouteStatus),
                Parse<RouteStateCause>(r.RouteStateCause!),
                ParseOrNull<RouteStatus>(r.RouteStateIntent),
                ParseOrNull<CancelMode>(r.RouteCancelMode),
                Utc(r.RouteStateSinceUtc ?? default),
                r.RouteStateDetail ?? "");
        DispatchCommandRecord? cmd = r.DispatchState == "None" ? null
            : new DispatchCommandRecord(r.DispatchCommandId!, r.DispatchRouteId!, r.DispatchCommitVersion ?? 0, Parse<DispatchStatus>(r.DispatchState));
        RequestProgressRecord? rp = r.ReqRequestId == null ? null
            : new RequestProgressRecord(
                r.ReqRequestId,
                geo.Global(r.ReqGoalLayer ?? r.LastLayer, r.ReqGoalCellIdx ?? 0),
                r.ReqBestDistance ?? 0,
                r.ReqNoProgress ?? 0,
                Utc(r.ReqRecoverySinceUtc),
                r.ReqExhausted ?? false);
        ResidualRecord? residual = r.ResidualRouteId == null ? null
            : new ResidualRecord(Ref(r.ResidualRouteId)!, r.ResidualConfirmed ?? 0, r.ResidualGranted ?? 0);
        var pose = new Pose(r.LastLayer, geo.Global(r.LastLayer, r.LastCellIdx), (TravelAxis)r.LastAxis);
        var basis = new PositionOrderKey(r.DeviceSessionId == null ? null : int.Parse(r.DeviceSessionId), r.LastSeq, Utc(r.LastDeviceUtc));
        return new VehicleSnapshot(
            r.RmsId,
            r.ModelId,
            r.TimingMultiplier,
            Parse<VehicleState>(r.VehicleState),
            pose,
            route,
            r.GrantedRouteId == null ? null : new StepMark(r.GrantedRouteId, r.GrantedStep),
            r.ConfirmedRouteId == null ? null : new StepMark(r.ConfirmedRouteId, r.ConfirmedStep),
            residual,
            ParseCells(r.ExtraCellsJson, geo, $"车{r.RmsId} 附加冻结格"),
            ParseCells(r.TailCellsJson, geo, $"车{r.RmsId} 车尾格"),
            continuation,
            r.Version,
            pending,
            rp,
            cmd,
            r.CommitVersion,
            (HeightState)r.HeightState,
            (LoadState)r.LoadState,
            rec,
            ClosingRouteId: r.Draining ? r.CurrentRouteId : null,
            OrderBasis: basis,
            RouteState: rs,
            LastEndedRequestId: r.LastEndedRequestId,
            LastEndedOutcome: ParseOrNull<RequestOutcome>(r.LastEndedOutcome),
            LastCompletedRequestId: r.LastCompletedRequestId,
            ModelVersion: r.ModelVersion,
            StateBeforeFreeze: Parse<VehicleState>(r.StateBeforeFreeze),
            CompletionSeen: r.CompletionSeen,
            LastConfirmedAtUtc: Utc(r.LastConfirmedAtUtc),
            LastOperationId: r.LastOperationId,
            Generation: r.Generation);
    }

    // ==================== route / route_step ====================

    internal static RouteRowModel ToRouteRow(
        string siteId,
        long buildId,
        long configVersion,
        VehicleSnapshot s,
        Route r,
        IReadOnlyList<RouteStepRowModel> steps,
        DateTime now,
        SiteMap? map)
    {
        var job = r.Job;
        var last = r.Poses[r.LastStep];
        int goalCell = r.Purpose == RoutePurpose.TemporaryEvasion && s.Continuation is { } c && c.TempRouteId == r.RouteId ? c.GoalCell : last.CellIdx;
        var geo = new CellGeo(map, last.Layer);
        return new RouteRowModel
        {
            SiteId = siteId,
            RouteId = r.RouteId,
            RmsId = s.RmsId,
            BuildId = buildId,
            ConfigVersion = configVersion,
            ModelId = s.ModelId,
            ModelVersion = s.ModelVersion,
            RequestId = job?.RequestId,
            JobId = job?.JobId,
            ClaimVersion = job?.ClaimVersion,
            JobKeyVersion = job?.Version,
            Purpose = r.Purpose.ToString(),
            Abortable = false,
            Priority = job?.Key.Priority ?? 0,
            OrderTimeUtc = job?.Key.OrderTimeUtc ?? now,
            FirstSubmittedAtUtc = job?.Key.OrderTimeUtc ?? now,
            LastStep = r.LastStep,
            TotalDurationSeconds = r.TotalDuration,
            TotalCost = r.TotalCost,
            OriginalGoalLayer = geo.Layer(goalCell),
            OriginalGoalCellIdx = geo.Local(goalCell),
            CommitVersion = r.CommitVersion,
            ContinuationId = r.ContinuationId,
            PayloadHash = Sha256(JsonSerializer.Serialize(steps.Select(x => new
            {
                step = x.Step,
                layer = x.Layer,
                cell_idx = x.CellIdx,
                axis = x.Axis,
                move_kind = x.MoveKind,
                from_axis = x.FromAxis,
                to_axis = x.ToAxis,
                from_height = x.FromHeight,
                to_height = x.ToHeight,
                from_load = x.FromLoad,
                to_load = x.ToLoad,
                stop_at_end = x.StopAtEnd,
                legal_stop = x.LegalStop,
                footprint_json = x.FootprintJson,
                resource_needs_json = x.ResourceNeedsJson,
                fixed_sec = x.FixedSec,
            }))),
            CreatedAtUtc = now,
        };
    }

    internal static List<RouteStepRowModel> ToStepRows(string siteId, Route r, SiteMap? map)
    {
        var rows = new List<RouteStepRowModel>(r.Poses.Count);
        for (int s = 0; s < r.Poses.Count; s++)
        {
            var p = r.Poses[s];
            var a = s < r.Actions.Count ? r.Actions[s] : null;
            var geo = new CellGeo(map, p.Layer);
            rows.Add(new RouteStepRowModel
            {
                SiteId = siteId,
                RouteId = r.RouteId,
                Step = s,
                Layer = p.Layer,
                CellIdx = geo.Local(p.CellIdx),
                Axis = (byte)p.Axis,
                MoveKind = a == null ? null : (byte)a.Kind,
                FromAxis = a?.FromAxis is TravelAxis fa ? (byte)fa : null,
                ToAxis = a?.ToAxis is TravelAxis ta ? (byte)ta : null,
                FromHeight = a?.FromHeight is HeightState fh ? (byte)fh : null,
                ToHeight = a?.ToHeight is HeightState th ? (byte)th : null,
                FromLoad = a?.FromLoad is LoadState fl ? (byte)fl : null,
                ToLoad = a?.ToLoad is LoadState tl ? (byte)tl : null,
                StopAtEnd = a?.StopAtEnd ?? false,
                LegalStop = r.LegalStops is { } ls && s < ls.Count && ls[s],
                FootprintJson = r.Footprints is { } fp && s < fp.Count ? CellsJson(geo, fp[s]) : "[]",
                ResourceNeedsJson = JsonSerializer.Serialize(r.Needs.Where(n => n.Step == s).Select(n => new
                {
                    kind = (int)n.Resource.Kind,
                    layer = n.Resource.Layer,
                    resource_id = n.Resource.Kind == ResourceKind.Cell ? new CellGeo(map, n.Resource.Layer).Local(n.Resource.CellIdx) : n.Resource.Id,
                })),
                FixedSec = a?.FixedSec,
            });
        }
        return rows;
    }

    internal static Route FromRouteRows(RouteRowModel r, IReadOnlyList<RouteStepRowModel> steps, SiteMap? map)
    {
        var ordered = steps.OrderBy(x => x.Step).ToList();
        if (ordered.Count != r.LastStep + 1 || ordered.Where((x, i) => x.Step != i).Any())
            throw new InvalidOperationException($"路线 {r.RouteId} 的步序不连续（应为 0..{r.LastStep}），拒绝加载");
        CellGeo Geo(int layer) => new(map, layer);
        var poses = ordered.Select(x => new Pose(x.Layer, Geo(x.Layer).Global(x.Layer, x.CellIdx), (TravelAxis)x.Axis)).ToList();
        var actions = ordered.Select(x => x.MoveKind == null ? null : new MoveAction(
            (MoveKind)x.MoveKind.Value,
            x.FromAxis is byte fa ? (TravelAxis)fa : null,
            x.ToAxis is byte ta ? (TravelAxis)ta : null,
            x.FromHeight is byte fh ? (HeightState)fh : null,
            x.ToHeight is byte th ? (HeightState)th : null,
            x.FromLoad is byte fl ? (LoadState)fl : null,
            x.ToLoad is byte tl ? (LoadState)tl : null,
            x.StopAtEnd,
            x.FixedSec)).ToList();
        var needs = new List<ResourceNeed>();
        var footprints = new List<IReadOnlyList<int>>();
        foreach (var x in ordered)
        {
            using (var doc = JsonDocument.Parse(x.ResourceNeedsJson))
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    var kind = (ResourceKind)e.GetProperty("kind").GetInt32();
                    int layer = e.GetProperty("layer").GetInt32(), rid = e.GetProperty("resource_id").GetInt32();
                    needs.Add(new ResourceNeed(x.Step, kind == ResourceKind.Cell ? Resource.Cell(layer, Geo(layer).Global(layer, rid)) : new Resource(kind, layer, -1, rid)));
                }
            footprints.Add(ParseCells(x.FootprintJson, Geo(x.Layer), $"路线 {r.RouteId} 第 {x.Step} 步占格"));
        }
        JobContext? job = r.JobKeyVersion == null ? null
            : new JobContext(r.JobId, new OrderKey(r.Priority, Utc(r.OrderTimeUtc), r.RmsId), r.JobKeyVersion.Value, r.RequestId, r.ClaimVersion);
        return new Route(
            r.RouteId,
            poses,
            actions,
            new List<CellWindow>(),
            needs,
            r.TotalDurationSeconds,
            r.TotalCost,
            true,
            LegalStops: ordered.Select(x => x.LegalStop).ToList(),
            Job: job,
            Purpose: Parse<RoutePurpose>(r.Purpose),
            CommitVersion: r.CommitVersion,
            ContinuationId: r.ContinuationId,
            Footprints: footprints.All(f => f.Count == 0) ? null : footprints);
    }

    // ==================== vehicle_intent ====================

    internal const string PendingKind = "Pending";
    internal const string ContinuationKind = "Continuation";

    internal static VehicleIntentRowModel ToIntentRow(string siteId, int rmsId, CellGeo geo, PendingRecord p) => new()
    {
        SiteId = siteId,
        RmsId = rmsId,
        IntentKind = PendingKind,
        GoalLayer = geo.Layer(p.GoalCell),
        GoalCellIdx = geo.Local(p.GoalCell),
        GoalAxis = null,
        Priority = p.Job.Key.Priority,
        OrderTimeUtc = p.Job.Key.OrderTimeUtc,
        JobId = p.Job.JobId,
        RequestId = p.Job.RequestId,
        ClaimVersion = p.Job.ClaimVersion,
        JobKeyVersion = p.Job.Version,
        TempRouteId = null,
        Reason = p.LastReason.ToString(),
        Purpose = p.Purpose.ToString(),
        TimerRetries = p.TimerRetries,
        ManualRequired = p.ManualRequired,
        ContinuationId = null,
        EligibleSinceUtc = null,
        AcceptedAtUtc = p.AcceptedUtc,
        SubmittedAtUtc = p.AcceptedUtc ?? p.Job.Key.OrderTimeUtc,
        QueueDeadlineUtc = null,
    };

    internal static VehicleIntentRowModel ToIntentRow(string siteId, int rmsId, CellGeo geo, ContinuationRecord c) => new()
    {
        SiteId = siteId,
        RmsId = rmsId,
        IntentKind = ContinuationKind,
        GoalLayer = geo.Layer(c.GoalCell),
        GoalCellIdx = geo.Local(c.GoalCell),
        GoalAxis = null,
        Priority = c.Job.Key.Priority,
        OrderTimeUtc = c.Job.Key.OrderTimeUtc,
        JobId = c.Job.JobId,
        RequestId = c.Job.RequestId,
        ClaimVersion = c.Job.ClaimVersion,
        JobKeyVersion = c.Job.Version,
        TempRouteId = c.TempRouteId,
        Reason = null,
        Purpose = null,
        TimerRetries = 0,
        ManualRequired = c.ManualRequired,
        ContinuationId = c.ContinuationId,
        EligibleSinceUtc = c.EligibleSinceUtc,
        AcceptedAtUtc = null,
        SubmittedAtUtc = c.Job.Key.OrderTimeUtc,
        QueueDeadlineUtc = c.TripDeadlineUtc,
    };

    internal static bool SameIntent(VehicleIntentRowModel a, VehicleIntentRowModel b) =>
        a.GoalLayer == b.GoalLayer && a.GoalCellIdx == b.GoalCellIdx && a.Priority == b.Priority && Ms(a.OrderTimeUtc) == Ms(b.OrderTimeUtc)
        && a.JobId == b.JobId && a.RequestId == b.RequestId && a.ClaimVersion == b.ClaimVersion && a.JobKeyVersion == b.JobKeyVersion
        && a.TempRouteId == b.TempRouteId && a.Reason == b.Reason && a.Purpose == b.Purpose && a.TimerRetries == b.TimerRetries
        && a.ManualRequired == b.ManualRequired && a.ContinuationId == b.ContinuationId && Ms(a.EligibleSinceUtc) == Ms(b.EligibleSinceUtc)
        && Ms(a.AcceptedAtUtc) == Ms(b.AcceptedAtUtc) && Ms(a.QueueDeadlineUtc) == Ms(b.QueueDeadlineUtc);

    private static long Ms(DateTime d) => d.Ticks / TimeSpan.TicksPerMillisecond;
    private static long? Ms(DateTime? d) => d is DateTime x ? Ms(x) : null;

    internal static PendingRecord ToPending(VehicleIntentRowModel x, SiteMap? map) => new(
        new CellGeo(map, x.GoalLayer).Global(x.GoalLayer, x.GoalCellIdx),
        new JobContext(x.JobId, new OrderKey(x.Priority, Utc(x.OrderTimeUtc), x.RmsId), x.JobKeyVersion, x.RequestId, x.ClaimVersion),
        Parse<RouteFailReason>(x.Reason!),
        Utc(x.AcceptedAtUtc),
        x.TimerRetries,
        x.ManualRequired,
        x.Purpose == null ? RoutePurpose.BusinessMove : Parse<RoutePurpose>(x.Purpose));

    internal static ContinuationRecord ToContinuation(VehicleIntentRowModel x, SiteMap? map) => new(
        new CellGeo(map, x.GoalLayer).Global(x.GoalLayer, x.GoalCellIdx),
        new JobContext(x.JobId, new OrderKey(x.Priority, Utc(x.OrderTimeUtc), x.RmsId), x.JobKeyVersion, x.RequestId, x.ClaimVersion),
        x.TempRouteId!,
        x.ContinuationId,
        Utc(x.QueueDeadlineUtc),
        Utc(x.EligibleSinceUtc),
        x.ManualRequired);

    // ==================== lease ====================

    internal static LeaseRowModel ToLeaseRow(string siteId, long buildId, Lease l, DateTime now, SiteMap? map) => new()
    {
        LeaseId = l.LeaseId,
        SiteId = siteId,
        BuildId = buildId,
        Layer = l.Resource.Layer,
        ResourceKind = (byte)l.Resource.Kind,
        ResourceId = l.Resource.Kind == ResourceKind.Cell ? new CellGeo(map, l.Resource.Layer).Local(l.Resource.CellIdx) : l.Resource.Id,
        OwnerRms = l.OwnerRmsId,
        DirectionMask = (byte)l.Direction,
        Status = (byte)l.Status,
        AcquiredAtUtc = l.AcquiredAtUtc,
        ReleasedAtUtc = l.Status == LeaseStatus.Released ? now : null,
        Reason = l.Reason ?? "",
        ReleaseReason = l.Status == LeaseStatus.Released ? l.Reason : null,
        ReleaseOpId = null,
        RouteId = l.RouteId,
        Step = l.Step,
        Version = 1,
        UpdatedAtUtc = now,
    };

    internal static Lease FromLeaseRow(LeaseRowModel x, SiteMap? map)
    {
        var kind = (ResourceKind)x.ResourceKind;
        var res = kind == ResourceKind.Cell
            ? Resource.Cell(x.Layer, new CellGeo(map, x.Layer).Global(x.Layer, x.ResourceId))
            : new Resource(kind, x.Layer, -1, x.ResourceId);
        return new Lease(
            x.LeaseId,
            res,
            x.OwnerRms,
            (DirectionMask)x.DirectionMask,
            (LeaseStatus)x.Status,
            Utc(x.AcquiredAtUtc),
            x.Reason ?? "",
            x.RouteId,
            x.Step);
    }
}
