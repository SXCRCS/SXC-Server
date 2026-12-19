using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>
/// 层间线头对头（真实内核，假车拿到许可就走）。两层同图，每层：
/// 第 3 行 x=2~9 是通道；x=2 向上是层间线（y=2、y=1，y=0 提升机格）；x=4 向上两格，尽头 y=1 是另一台提升机格；x=6 向上两格是能让车的岔道（车身连车尾要完全让出通道，所以要两格）。
/// </summary>
static class StandoffTests
{
    private const int W = 10, H = 4;
    private static int At(int layer, int x, int y) => (layer - 1) * W * H + y * W + x;

    public static async Task RunAsync(Action<bool, string> check)
    {
        // 车 1 在 -03 位取完货要出来，车 2 已有路线要进 -02 位，停在口上
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(2, At(1, 9, 3));
            var go = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 1), requestId: "IN");
            check(go.Accepted, "头对头：车 2 进层间线的路线受理");
            await s.AddAsync(1, At(1, 2, 2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            bool done = await s.UntilAsync(() => s.Cell(1) == At(1, 9, 3) && s.Cell(2) == At(1, 2, 1));
            check(done, $"头对头：外面的车先退开，两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
            check(s.Visited.Contains((2, At(1, 6, 1))) && !s.Visited.Any(v => s.Lifts.Contains(v.Cell)), "让路：退到 x=6 的岔道，不躲进更近的提升机格");
        }
        // 一前一后进同一条层间线：前车排队去里格，后车的路线先定了外格
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 2), requestId: "OUTER");
            await s.AddAsync(1, At(1, 2, 3));
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 3, 3)), "一前一后：后车开到前车后面停下");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 2, 1), requestId: "INNER");
            bool done = await s.UntilAsync(() => s.Cell(1) == At(1, 2, 1) && s.Cell(2) == At(1, 2, 2));
            check(done, $"一前一后：后车预定了外格挡住前车，后车先退开，两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
        }
        // 前车就站在后车预定的外格上，要往里格走
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 2), requestId: "OUTER");
            await s.AddAsync(1, At(1, 2, 2));
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 2, 3)), "站在预定格上：后车开到前车后面停下");
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 2, 1), requestId: "INNER");
            bool done = await s.UntilAsync(() => s.Cell(1) == At(1, 2, 1) && s.Cell(2) == At(1, 2, 2));
            check(done, $"站在预定格上：后车先退开，两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
        }
        // 退让以后，原终点上有车在等提升机：等它真走了再回去，不按它的计划提前开回去把出口又堵上
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(2, At(1, 9, 3));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 1), requestId: "IN");
            await s.AddAsync(1, At(1, 2, 2));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 6, 1)), "退让后回去：外面的车已退开");
            s.Hold.Add(3);
            await s.AddAsync(3, At(1, 2, 1));
            check((await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 3, At(2, 9, 3), requestId: "UP")).Accepted, "退让后回去：原终点上的车要乘提升机走，先等着");
            await s.UntilAsync(() => false, 20);   // 不到续程期限（30 拍）；过了期限要靠车报空闲恢复，假车不报
            check(s.Cell(2) == At(1, 6, 1), $"退让后回去：原终点上还停着车时不回去（车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
            s.Hold.Clear();
            check(await s.UntilAsync(() => s.Cell(2) == At(1, 2, 1) && s.Cell(3) == At(2, 9, 3)), "退让后回去：它走了以后接着去原终点" + await s.WhyAsync());
        }
        // 两台都没有路线，各自要走的路被对方占着
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 2, 2));
            await s.AddAsync(2, At(1, 3, 3));
            var a = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            var b = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 2, 1), requestId: "IN");
            check(a.Queued && b.Queued, "互相堵路：两台都在排队");
            bool done = await s.UntilAsync(() => s.Cell(1) == At(1, 9, 3) && s.Cell(2) == At(1, 2, 1));
            check(done, $"互相堵路：一台先退开，两台都走到终点（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）{await s.WhyAsync()}");
        }
        // 出口被一台不动的车堵住：同层移动只能排队，不能坐提升机从别的层绕过去
        await using (var s = await Site.CreateAsync())
        {
            await s.AddAsync(1, At(1, 2, 2));
            await s.AddAsync(2, At(1, 3, 3));
            var r = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 9, 3), requestId: "OUT");
            check(!r.Accepted && r.Queued, "同层移动：本层的路被挡住时排队，不乘提升机绕到别的层");
            r = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(2, 9, 3), requestId: "UP");
            check(r.Accepted && await s.UntilAsync(() => s.Cell(1) == At(2, 9, 3)), "去别的层照常乘提升机");
        }
    }

    private sealed class Site : IAsyncDisposable
    {
        public required SiteRuntime Runtime;
        public required HashSet<int> Lifts;
        public readonly List<(int RmsId, int Cell)> Visited = [];
        public readonly HashSet<int> Hold = [];   // 有许可也先不走的车
        private readonly FakeVehicles _cars = new();
        private readonly FakeClock _clock = new();
        private SiteSnapshot _snap = null!;

        public static Task<Site> CreateAsync()
        {
            HashSet<(int, int)> open = [.. Enumerable.Range(2, 8).Select(x => (x, 3)), (2, 2), (2, 1), (2, 0), (4, 2), (4, 1), (6, 2), (6, 1)];
            var cells = Enumerable.Range(0, 2 * W * H).Select(i => new CellMeta(i, i % W, i % (W * H) / W, open.Contains((i % W, i % (W * H) / W)) ? CellType.Road : CellType.Wall)).ToArray();
            FacilityResource Lift(int id, int cell) => new(ResourceKind.Lift, id, $"L{id}", [new(1, cell), new(2, cell)], LiftSecPerLayer: 5, LiftFixedSec: 5);
            var map = new SiteMap(W, H, cells, Layers: [1, 2], Facilities: [Lift(1, 2), Lift(2, W + 4)]);
            var s = new Site { Runtime = null!, Lifts = map.LiftCells() };
            s.Runtime = new SiteRuntime(map, [new FourWayModelAdapter("m")], s._cars, s._cars, s._clock);
            return Task.FromResult(s);
        }

        /// <summary>内核告警（只在失败时有用）</summary>
        public async Task<string> WhyAsync() => Environment.GetEnvironmentVariable("STANDOFF_TRACE") != "1" ? "" : string.Concat((await Runtime.QueryAsync()).Alarms.Take(40).Select(a => $"\n    {a.UtcAt:mm:ss} {a.Message}"));

        public int Cell(int id) => _snap.Vehicles.Single(v => v.RmsId == id).LastConfirmed.CellIdx;

        public async Task AddAsync(int id, int cell)
        {
            var pose = new Pose(cell / (W * H) + 1, cell, TravelAxis.Main);
            await Runtime.RegisterVehicleAsync(id, "m", pose);
            _cars.Report(id, null, pose);
            _snap = await Runtime.QueryAsync();
        }

        /// <summary>一拍一拍走：有许可的车每拍走一步，到末步报完成；默认最多 5 分钟</summary>
        public async Task<bool> UntilAsync(Func<bool> done, int ticks = 300)
        {
            for (int i = 0; i < ticks && !done(); i++)
            {
                _clock.Advance(1000);
                foreach (var v in (await Runtime.QueryAsync()).Vehicles.Where(v => v.RouteId is not null && !Hold.Contains(v.RmsId)).ToList())
                {
                    var route = (await Runtime.QueryAsync()).Routes.First(r => r.Route.RouteId == v.RouteId).Route;
                    if (v.ConfirmedStep < v.GrantedStep)
                    {
                        var to = route.Poses[v.ConfirmedStep + 1];
                        _cars.Report(v.RmsId, v.RouteId, to);
                        Visited.Add((v.RmsId, to.CellIdx));
                    }
                    else if (v.ConfirmedStep == route.LastStep) _cars.Finish(v.RmsId, route.RouteId, route.LastStep);
                }
                await Runtime.PumpAsync();
                _snap = await Runtime.QueryAsync();
            }
            return done();
        }

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();
    }

    private sealed class FakeClock : IClock
    {
        public DateTime UtcNow { get; private set; } = new(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);
        public void Advance(int ms) => UtcNow = UtcNow.AddMilliseconds(ms);
    }

    private sealed class FakeVehicles : IVehicleCommandPort, IVehicleEventPort
    {
        private long _seq;
        public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) { TaskProgress?.Invoke(new(rmsId, route.RouteId, KernelTaskStatus.Accepted)); return Task.CompletedTask; }
        public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default) => Task.CompletedTask;
        public Task InvalidateCommandsAsync(int rmsId, string requestId, CancellationToken ct = default) => Task.CompletedTask;
        public void Report(int id, string? route, Pose pose) => PositionChanged?.Invoke(new(id, route, ++_seq, null, PositionSource.CellArrival, pose));
        public void Finish(int id, string route, int step) => TaskProgress?.Invoke(new(id, route, KernelTaskStatus.Completed, step));
        public event Action<VehiclePositionEvent>? PositionChanged;
        public event Action<VehicleTaskProgress>? TaskProgress;
#pragma warning disable CS0067
        public event Action<VehicleOffline>? Offline;
        public event Action<VehicleCommandsInvalidated>? CommandsInvalidated;
        public event Action<VehicleFaulted>? Faulted;
        public event Action<VehicleOnline>? Online;
        public event Action<VehicleTelemetry>? Telemetry;
#pragma warning restore CS0067
    }
}
