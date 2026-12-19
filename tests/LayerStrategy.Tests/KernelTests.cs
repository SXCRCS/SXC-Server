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
    }

    private sealed class Site : IAsyncDisposable
    {
        public required SiteRuntime Runtime; public required DispatchCoordinator Coordinator; public required StrategySnapshotBuilder Builder;
        public required InMemoryJobStore Store; public required StrategyConfig Config;
        private int _n;

        public static async Task<Site> CreateAsync(int? cap, bool auto = false)
        {
            var map = World.Map(3) with { TickMs = 100, Config = new KernelConfig(AutoRecoverOnReconnect: false) };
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
            foreach (int id in new[] { 1, 2, 3 }) telemetry.Report(id, 80, DateTime.UtcNow, 1);
            var store = new InMemoryJobStore("s");
            var builder = new StrategySnapshotBuilder("s", rt, map, () => cfg, store, telemetry, [], [], () => DateTime.UtcNow, DateTime.UtcNow);
            var co = new DispatchCoordinator("s", cfg, map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, store, new KernelMoveGateway(rt), builder,
                new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => DateTime.UtcNow);
            return new Site { Runtime = rt, Coordinator = co, Builder = builder, Store = store, Config = cfg };
        }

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

    private sealed class FakeVehicles : IVehicleCommandPort, IVehicleEventPort
    {
        private long _seq;
        public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default) => Task.CompletedTask;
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
