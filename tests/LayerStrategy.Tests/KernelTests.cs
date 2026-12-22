using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>真实内核 + 派车执行器 + 内存作业库：上限从快照、派车、提交整条链路都生效。1、2 号车在第 1 层，3 号车停在第 2 层维护。</summary>
static class KernelTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        await using (var s = await Site.CreateAsync(cap: 1))
        {
            await s.AddJobAsync("A");
            await s.TickAsync(() => s.Coordinator.ReportsSnapshot().Any(r => r.Dispatch?.Skipped.Any(k => k.Reason == SkipReason.LayerFull) == true));
            check(s.Store.Get("A")!.Status == JobStatus.New, "真实内核：第 2 层上限 1、已停着 1 台维护车，别层的车不派过去");

            var manual = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, World.Cell(2, 60));
            check(manual.Accepted, "真实内核：人工换层不受上限限制");
            var snap = await s.Builder.BuildAsync();
            check(snap.Vehicles.Single(v => v.RmsId == 1).HeadingLayers is [2] && new LayerCapacity(snap, s.Config.Layer) is var n && n.Count(2) == 2 && n.Count(1) == 2,
                "真实内核：人工换层途中的车，目标层算上，起始层离开前也还算");
        }
        await using (var s = await Site.CreateAsync(cap: 2))
        {
            await s.AddJobAsync("A"); await s.AddJobAsync("B");
            await s.TickAsync(() => s.Store.All().Any(j => j.ClaimedBy is not null));
            for (int i = 0; i < 10; i++) { await s.Coordinator.TickAsync((await s.Runtime.QueryAsync()).NowTick); await Task.Delay(50); }
            check(s.Store.All().Count(j => j.ClaimedBy is not null) == 1 && s.Store.Get("A")!.ClaimedBy is not null, "真实内核：上限 2 时只放 1 台进去，另一单等名额");
        }
        await using (var s = await Site.CreateAsync(cap: null))
        {
            await s.AddJobAsync("A"); await s.AddJobAsync("B");
            await s.TickAsync(() => s.Store.All().All(j => j.ClaimedBy is not null));
            check(true, "真实内核：没设上限时两单都派出");
        }
        // 第 2 层是保留车层、只有维护车，第 3 层有任务但还不能派：两层同时缺车，两台车各去一层
        await using (var s = await Site.CreateAsync(cap: null, auto: true))
        {
            await s.Store.AddAsync(new JobRecord
            {
                JobId = "W", Kind = IntentKind.Transport, Pickup = new PoseGoal(3, World.Cell(3, 60)), Dropoff = new PoseGoal(3, World.Cell(3, 80)),
                OrderTimeUtc = DateTime.UtcNow, PreconditionsMet = false,
            });
            IEnumerable<JobRecord> Moves() => s.Store.All().Where(j => j.JobId.StartsWith("LYR-") && j.ClaimedBy is not null);
            await s.TickAsync(() => Moves().Count() == 2);
            check(Moves().Select(j => j.ClaimedBy!.Value).Order().SequenceEqual([1, 2]) && Moves().Select(j => j.Pickup.Layer).Order().SequenceEqual([2, 3]),
                "真实内核：两层同时缺车，自动调车同时发出两台、各去一层");
        }
        // 车本来就停在桩上：不用移动，直接充电，开始和结束都要记
        await using (var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 100))))
        {
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService));
            string job = s.Store.All().Single(j => j.Kind == IntentKind.Charging && j.ClaimedBy == 1).JobId;
            check(s.Charges.SequenceEqual([$"开始 {job} 车1 C1 25"]), "真实内核：停在桩上原地充电，记下开始时的车、桩和电量");
            s.Telemetry.Report(1, 95, DateTime.UtcNow, 2);
            await s.TickAsync(() => s.Store.Get(job)!.Status == JobStatus.Completed);
            check(s.Charges.Last() == $"结束 {job} 95" && s.Charges.Count == 2, "真实内核：原地充电正常结束，记下结束电量");
        }
        // 停用充电位：1 号车电量 25 去充电，途中停用它要去的桩
        ChargerConfig[] two = [new("C1", 1, World.Cell(1, 110)), new("C2", 1, World.Cell(1, 60))];
        await using (var s = await Site.CreateAsync(cap: null, chargers: two))
        {
            JobRecord Charging() => s.Store.All().Single(j => j.Kind == IntentKind.Charging && JobRules.IsActive(j.Status));
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.Dispatched));
            var old = Charging(); var target = two.Single(c => c.Code == old.ChargerCode); var other = two.Single(c => c.Code != old.ChargerCode);
            s.Telemetry.Report(1, 4, DateTime.UtcNow, 2);
            var refused = await s.DisableAsync(target);
            check(refused.Result is null && refused.LowSoc is [1] && !(await s.Runtime.QueryAsync()).IsChargerDisabled(target.CellIdx) && Charging().JobId == old.JobId,
                "真实内核：途中的车电量低于关机保护线，不停用，车继续去该桩");

            s.Telemetry.Report(1, 15, DateTime.UtcNow, 3);
            var done = await s.DisableAsync(target);
            check(done.Result is { Accepted: true } && done.Redirected is [1] && (await s.Builder.BuildAsync()).Chargers.Single(c => !c.Healthy).Code == target.Code,
                "真实内核：停用充电位，途中的车取消去该桩，选桩把该桩当不可用");
            await s.TickAsync(() => s.Store.Get(old.JobId)!.Status == JobStatus.Cancelled && s.Store.All().Any(j => j.JobId != old.JobId && j.Kind == IntentKind.Charging && j.Status == JobStatus.Dispatched));
            check(Charging() is { ClaimedBy: 1 } again && again.ChargerCode == other.Code, "真实内核：停稳后重新选桩，电量 15% 也照样派去另一个充电位");

            await s.Runtime.ManualAsync(new ManualCommand.ReleaseResourceQuarantine(Resource.ChargingPoint(target.CellIdx)));
            check((await s.Builder.BuildAsync()).Chargers.All(c => c.Healthy), "真实内核：启用后该充电位重新参与选桩");
        }
        // 车已经在桩上充电：停用不打断
        await using (var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 100))))
        {
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService));
            var at = new ChargerConfig("C1", 1, World.Cell(1, 100));
            var r = await s.DisableAsync(at);
            string job = s.Store.All().Single(j => j.Kind == IntentKind.Charging).JobId;
            for (int i = 0; i < 10; i++) { await s.Coordinator.TickAsync((await s.Runtime.QueryAsync()).NowTick); await Task.Delay(20); }
            check(r.Result is { Accepted: true } && r.Redirected.Count == 0 && s.Store.Get(job)!.Status == JobStatus.InService, "真实内核：停用时已在桩上的车继续充电");
            s.Telemetry.Report(1, 95, DateTime.UtcNow, 2);
            await s.TickAsync(() => s.Store.Get(job)!.Status == JobStatus.Completed);
            check(true, "真实内核：桩已停用，桩上的车照常充完结束");
        }
        // 充到一半被遥控开走：停稳、位置确认后充电作业自动作废，电量还低就重新派去充
        await using (var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 100))))
        {
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService));
            string job = s.Store.All().Single(j => j.Kind == IntentKind.Charging).JobId;
            var moved = await s.Runtime.ManualAsync(new ManualCommand.RegisterPosition(1, World.Cell(1, 105), "测试"));
            s.Vehicles.Report(1, 1, World.Cell(1, 105));
            await s.TickAsync(() => s.Store.Get(job)!.Status == JobStatus.Cancelled);
            check(moved.Accepted && s.Store.Get(job)!.ClaimedBy is null && s.Coordinator.AlarmsSnapshot().Count(a => a.Contains(job) && a.Contains("已自动作废")) == 1,
                "真实内核：充到一半离开充电位，充电作业自动作废并报警一次");
            await s.TickAsync(() => s.Store.All().Any(j => j.JobId != job && j.Kind == IntentKind.Charging && j is { Status: JobStatus.Dispatched, ClaimedBy: 1 }));
            check(true, "真实内核：作废后车不再被占着，电量还低就重新派去充电");
        }
        // 人工去充电 / 结束充电：2 号车在 140 格，电量 80
        var quick = new ChargingConfig(Enabled: true, IdleWaitLowSec: 0, IdleWaitHighSec: 0, EvalPeriodSeconds: 0.05, CooldownTicks: 1, RechargeBelowSoc: 70, MaxQueueLength: 0);
        await using (var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 110)), charging: quick))
        {
            JobRecord? Of(int rms) => s.Store.All().SingleOrDefault(j => j.Kind == IntentKind.Charging && j.ClaimedBy == rms && JobRules.IsActive(j.Status));
            async Task RunAsync(int ms) { var until = DateTime.UtcNow.AddMilliseconds(ms); await s.TickAsync(() => DateTime.UtcNow > until); }
            s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
            check(await s.Coordinator.GoChargeAsync(2) is { Done: false }, "人工去充电：内核还没恢复时不接受");
            await RunAsync(300);
            check(s.Store.All().All(j => j.Kind != IntentKind.Charging), "人工去充电：电量 80% 自动不会去充");
            var go = await s.Coordinator.GoChargeAsync(2);
            var job = Of(2);
            check(go.Done && job is { Status: JobStatus.Dispatched, ChargerCode: "C1" } && JobRules.IsFullChargeJob(job.JobId), "人工去充电：选好桩就出发，充到 100% 才算完：" + go.Message);
            check(await s.Coordinator.GoChargeAsync(2) is { Done: false }, "人工去充电：已经在去的路上，不重复下发");
            check(await s.Coordinator.GoChargeAsync(1) is { Done: false }, "人工去充电：桩有车要去了，别的车不能再去");
            check(await s.Coordinator.GoChargeAsync(3) is { Done: false }, "人工去充电：检修中的车不能去");
            s.Telemetry.Report(2, 25, DateTime.UtcNow, 2);
            check(await s.Coordinator.EndChargeAsync(2, 0) is { Done: false } && Of(2) is not null, "人工结束充电：电量低于低电量线时不让结束");
            s.Telemetry.Report(2, 50, DateTime.UtcNow, 3);
            var end = await s.Coordinator.EndChargeAsync(2, 0);
            check(end.Done, "人工结束充电：还在路上就取消：" + end.Message);
            await s.TickAsync(() => s.Store.Get(job!.JobId)!.Status == JobStatus.Cancelled);
            await RunAsync(600);
            check(Of(2) is null, "人工结束充电：之后电量 50% 空闲也不自动去充");
            check(await s.Coordinator.EndChargeAsync(2, 0) is { Done: false }, "人工结束充电：没在充电的车没有可结束的");
            s.Telemetry.Report(2, 20, DateTime.UtcNow, 4);
            await s.TickAsync(() => Of(2) is { Status: JobStatus.Dispatched });
            check(true, "人工结束充电：电量低于低电量线照样自动去充");
        }
        await using (var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 140)), charging: quick))
        {
            s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService));
            string job = s.Store.All().Single(j => j.Kind == IntentKind.Charging).JobId;
            check(await s.Coordinator.GoChargeAsync(2) is { Done: false }, "人工去充电：已经在桩上充电，不重复下发");
            var end = await s.Coordinator.EndChargeAsync(2, 0);
            check(!end.Done && s.Store.Get(job)!.Status == JobStatus.InService, "人工结束充电：没有能停的点就不结束，接着充：" + end.Message);
        }
    }

    private sealed class Site : IAsyncDisposable
    {
        public required SiteRuntime Runtime; public required DispatchCoordinator Coordinator; public required StrategySnapshotBuilder Builder;
        public required InMemoryJobStore Store; public required StrategyConfig Config;
        public required TelemetryStore Telemetry; public required List<string> Charges; public required FakeVehicles Vehicles;
        private int _n;

        public static async Task<Site> CreateAsync(int? cap, bool auto = false, ChargerConfig? charger = null, ChargerConfig[]? chargers = null, ChargingConfig? charging = null)
        {
            chargers ??= charger == null ? [] : [charger];
            var map = World.Map(3) with { TickMs = 100, Config = new KernelConfig(AutoRecoverOnReconnect: false) };
            map = map with { Cells = map.Cells.Select(c => chargers.Any(x => x.CellIdx == c.CellIdx) ? c with { Type = CellType.Charger } : c).ToArray() };
            var io = new FakeVehicles();
            var model = new FourWayModelAdapter("m");
            var rt = new SiteRuntime(map, [model], io, io, new SystemClock());
            foreach (var (id, cell) in new[] { (1, World.Cell(1, 100)), (2, World.Cell(1, 140)), (3, World.Cell(2, 190)) })
            {
                await rt.RegisterVehicleAsync(id, "m", new Pose(map.LayerOf(cell), cell, TravelAxis.Main));
                io.Report(id, map.LayerOf(cell), cell);
            }
            await rt.ManualAsync(new ManualCommand.EnterMaintenance(3, "检修", "测试"));
            var cfg = StrategyConfig.Default(map.ConfigVersion) with
            {
                Layer = new LayerConfig(AllowChangeLayer: true, MaxVehicles: cap is int n ? new Dictionary<int, int> { [2] = n } : null, CrossLayerOrderDelaySec: 300),
            };
            if (auto)
                cfg = cfg with { Layer = cfg.Layer with { LayerRebalanceEnabled = true, AllowChangeLayerSoc = 45, ReservedLayers = [2], EvalPeriodSeconds = 1, DebounceSeconds = 0, MinStaySeconds = 0,
                    FreeParkingCells = new Dictionary<int, IReadOnlyList<int>> { [2] = [World.Cell(2, 45)], [3] = [World.Cell(3, 45)] } } };
            var telemetry = new TelemetryStore();
            foreach (int id in new[] { 1, 2, 3 }) telemetry.Report(id, chargers.Length > 0 && id == 1 ? 25 : 80, DateTime.UtcNow, 1);
            if (chargers.Length > 0) cfg = cfg with { Charging = charging ?? new ChargingConfig(Enabled: true) };
            var memory = new InMemoryJobStore("s");
            var charges = new List<string>();
            var store = new ChargeLog(memory, charges);
            var builder = new StrategySnapshotBuilder("s", rt, map, () => cfg, store, telemetry, [], chargers, () => DateTime.UtcNow, DateTime.UtcNow);
            var co = new DispatchCoordinator("s", cfg, map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, store, new KernelMoveGateway(rt), builder,
                new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => DateTime.UtcNow);
            return new Site { Runtime = rt, Coordinator = co, Builder = builder, Store = memory, Config = cfg, Telemetry = telemetry, Charges = charges, Vehicles = io };
        }

        public async Task<(ManualResult? Result, IReadOnlyList<int> LowSoc, IReadOnlyList<int> Redirected)> DisableAsync(ChargerConfig c) =>
            await Coordinator.DisableChargerAsync(c, () => Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.ChargingPoint(c.CellIdx), "坏桩")),
                (await Runtime.QueryAsync()).NowTick, "坏桩");

        public Task AddJobAsync(string id) => Store.AddAsync(new JobRecord
        {
            JobId = id, Kind = IntentKind.Transport, Pickup = new PoseGoal(2, World.Cell(2, 60 + _n)), Dropoff = new PoseGoal(2, World.Cell(2, 80 + _n)),
            OrderTimeUtc = DateTime.UtcNow.AddSeconds(_n++),
        });

        public async Task TickAsync(Func<bool> done)
        {
            var limit = DateTime.UtcNow.AddSeconds(15);
            while (!done())
            {
                if (DateTime.UtcNow > limit)
                    throw new InvalidOperationException("15 秒内没有等到结果：" + string.Join(" / ", Store.All().Select(j => $"{j.JobId} {j.Status} 车{j.ClaimedBy}"))
                        + "；" + string.Join(" / ", Coordinator.AlarmsSnapshot()) + "；" + string.Join(" / ", Coordinator.ReportsSnapshot().SelectMany(r => r.Dispatch?.Skipped ?? []).Select(k => $"{k.JobId} {k.Reason} {k.Detail}").Distinct()));
                await Coordinator.TickAsync((await Runtime.QueryAsync()).NowTick);
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();
    }

    /// <summary>内存作业库，另外记下充电的开始和结束</summary>
    private sealed class ChargeLog(InMemoryJobStore inner, List<string> log) : IJobStore
    {
        public Task AddAsync(JobRecord job) => inner.AddAsync(job);
        public IReadOnlyList<JobRecord> All() => inner.All();
        public JobRecord? Get(string jobId) => inner.Get(jobId);
        public Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick) => inner.TryClaimAsync(jobId, expectedVersion, rmsId, nowTick);
        public Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null) =>
            inner.TransitionAsync(jobId, claimVersion, from, to, nowTick, mutate);
        public Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason) => inner.ReleaseToPoolAsync(jobId, claimVersion, nowTick, reason);
        public Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick) => inner.CompleteAsync(jobId, claimVersion, nowTick);
        public IReadOnlyDictionary<string, int> PortRemaining() => inner.PortRemaining();
        public Task<IReadOnlyList<OutboxEvent>> DrainOutboxAsync() => inner.DrainOutboxAsync();
        public Task AppendOutboxAsync(OutboxEvent e) => inner.AppendOutboxAsync(e);
        public Task ChargeStartedAsync(JobRecord job, double? soc) { log.Add($"开始 {job.JobId} 车{job.ClaimedBy} {job.ChargerCode} {soc}"); return Task.CompletedTask; }
        public Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => inner.AddEvasionStatsAsync(day, rows);
        public Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => inner.SetEvasionAdviceAsync(day, rows);
        public Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since) => inner.LoadEvasionStatsAsync(since);
        public Task ChargeEndedAsync(string jobId, double? soc) { log.Add($"结束 {jobId} {soc}"); return Task.CompletedTask; }
    }

    private sealed class FakeVehicles : IVehicleCommandPort, IVehicleEventPort
    {
        private long _seq;
        private readonly Dictionary<int, string> _route = [];
        public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) { _route[rmsId] = route.RouteId; return Task.CompletedTask; }
        /// <summary>车还在起点：取消后回报停在第 0 步</summary>
        public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default)
        {
            TaskProgress?.Invoke(new(rmsId, _route[rmsId], KernelTaskStatus.Cancelled, StopStep: 0));
            return Task.CompletedTask;
        }
        public Task InvalidateCommandsAsync(int rmsId, string requestId, CancellationToken ct = default) => Task.CompletedTask;
        public void Report(int id, int layer, int cell) => PositionChanged?.Invoke(new(id, null, ++_seq, null, PositionSource.CellArrival, new Pose(layer, cell, TravelAxis.Main)));
        public event Action<VehiclePositionEvent>? PositionChanged;
#pragma warning disable CS0067
        public event Action<VehicleOffline>? Offline;
        public event Action<VehicleCommandsInvalidated>? CommandsInvalidated;
        public event Action<VehicleTaskProgress>? TaskProgress;
        public event Action<VehicleFaulted>? Faulted;
        public event Action<VehicleOnline>? Online;
        public event Action<VehicleTelemetry>? Telemetry;
#pragma warning restore CS0067
    }
}
