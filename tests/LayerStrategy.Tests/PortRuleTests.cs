using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>一条层间线一台车、挡路时不派、送货途中里侧空了、放回以后叫谁让、提交失败接着试</summary>
static partial class EvasionTests
{
    private sealed partial class Site
    {
        /// <summary>站台检测结果（取、放都用它），每拍报一次；为空 = 不检测站台</summary>
        public StationState? Stations;
        /// <summary>车号 → 它在等哪台提升机的任务组结束</summary>
        public Func<int, int?>? BlockedLift;
        public Func<int, (int, int)?>? WaitLift;   // 这台车停着在等哪台提升机、它的故障码
        public Func<IMoveGateway, IMoveGateway>? Wrap;
    }

    /// <summary>第一次提交说在排队，其实没送到内核（同重启时排队记录丢了）</summary>
    public class QueuedLostHook : System.Reflection.DispatchProxy
    {
        private IMoveGateway _inner = null!;
        private bool _done;
        public static IMoveGateway Of(IMoveGateway inner) { var p = Create<IMoveGateway, QueuedLostHook>(); ((QueuedLostHook)(object)p)._inner = inner; return p; }
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
        {
            if (m!.Name != nameof(IMoveGateway.SubmitAsync) || _done) return m.Invoke(_inner, a);
            _done = true;
            return Task.FromResult(new SubmitOutcome(SubmitStatus.Queued, "测试：排队"));
        }
    }

    public static Task PortAsync(Action<bool, string> check) => AllAsync([.. PortCases(check), .. WaitCases(check), .. PutBackCases(check), .. UnbindCases(check), () => KernelTests.MaintenanceAsync(check)]);
    public static Task UnbindAsync(Action<bool, string> check) => AllAsync(UnbindCases(check));

    private static async Task AllAsync(IEnumerable<Func<Task>> cases)
    {
        var failed = new List<string>();
        await Task.WhenAll(cases.Select(async run => { try { await run(); } catch (Exception ex) { lock (failed) failed.Add(ex.Message); } }));
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed));
    }

    private static string Text(TaskWait? w) => w is null ? "没有提示" : $"{w.Code} 车{w.RmsId}";

    /// <summary>站台那一格是 Line[0]，层间线是 Line 整条，从第 4 行的 (7,4) 进出</summary>
    private static IEnumerable<Func<Task>> PortCases(Action<bool, string> check) =>
    [
        // 前一台取了货、还没开出层间线：下一单不派
        async () =>
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(6, 4));
            await s.AddAsync(2, At(2, 4));
            s.Stations = StationState.Ready;
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("IN1", Line[0], Down[0][4]);
            await s.RunAsync(() => store.Get("IN1")!.ClaimedBy is int r && s.Cell(r) == Line[0] && s.Idle(r), 40);
            int first = store.Get("IN1")!.ClaimedBy!.Value;
            await s.JobAsync("IN2", Line[0], Down[1][4]);
            await s.RunAsync(() => false, 5);
            var before = co.WaitsSnapshot().GetValueOrDefault("IN2");
            s.Hold.Add(first);
            await s.PickedUpAsync(first, "IN1");
            await s.RunAsync(() => false, 8);
            var after = co.WaitsSnapshot().GetValueOrDefault("IN2");
            check(store.Get("IN2")!.Status == JobStatus.New && before is { Code: TaskWait.PortCar } && before.RmsId == first && after is { Code: TaskWait.PortCar } && after.RmsId == first,
                $"前一台取了货、还在层间线里：下一单不派，提示在等哪台车（取走前 {Text(before)}，取走后 {Text(after)}，{store.Get("IN2")!.Status}）");
            s.Hold.Remove(first);
            bool inLine = true;
            bool sent = await s.RunAsync(() => { if (store.Get("IN2")!.Status == JobStatus.New) inLine = Line.Contains(s.Cell(first)); return store.Get("IN2")!.Status == JobStatus.Dispatched; }, 60);
            check(sent && !inLine, "前一台开出层间线以后：自动派下一单");
        },
        // 别的车停在层间线里、一时没走：不派车去取
        async () =>
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(4, 4));
            await s.AddAsync(2, Line[1]);
            s.Stations = StationState.Ready;
            s.Soc[2] = 25;   // 自己不接单
            s.Hold.Add(2);
            var (store, co) = s.StartDispatch(new ChargingConfig(Enabled: true));
            await s.JobAsync("IN", Line[0], Down[0][4]);
            await s.RunAsync(() => false, 8);
            var w = co.WaitsSnapshot().GetValueOrDefault("IN");
            check(store.Get("IN") is { Status: JobStatus.New } && w is { Code: TaskWait.PortCar, RmsId: 2 }, $"层间线里停着别的车：不派车去取货，提示是哪台车（{Text(w)}，{store.Get("IN")!.Status}）");
            s.Hold.Remove(2);
            check(await s.RunAsync(() => store.Get("IN") is { ClaimedBy: 1 } && !Line.Contains(s.Cell(2)), 60), $"那台车离开以后：自动派车（车2 在 {s.Cell(2)}）");
        },
        // 同一条线里两张起点不同的单、两台空车：只派一台
        async () =>
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(6, 4));
            await s.AddAsync(2, At(2, 4));
            s.Stations = StationState.Ready;
            var (store, _) = s.StartDispatch(null);
            await s.JobAsync("IN1", Line[0], Down[0][4]);
            await s.JobAsync("IN2", Line[1], Down[1][4]);
            await s.RunAsync(() => store.All().Any(j => j.Status == JobStatus.Dispatched), 10);
            await s.RunAsync(() => false, 3);
            check(store.All().Count(j => j.Kind == IntentKind.Transport && j.ClaimedBy is not null) == 1, $"同一条层间线、同一轮两张单：只派一台（{string.Join("，", store.All().Select(j => $"{j.JobId} {j.Status} 车{j.ClaimedBy}"))}）");
        },
        // 解绑后还没完成、取消的取货单占着这个入口：后来的不派
        async () =>
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(6, 4));
            s.Stations = StationState.Ready;
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("IN1", Line[0], Down[0][4]);
            await s.RunAsync(() => store.Get("IN1") is { ClaimedBy: 1 } && s.Cell(1) == Line[0] && s.Idle(1), 40);
            await co.HoldForManualAsync("IN1", 0, "测试", alarm: false);
            check(await co.UnbindAsync("IN1", 0, redispatch: false) is null, "取货单转人工后解绑");
            await s.RunAsync(() => !Line.Contains(s.Cell(1)) && s.Idle(1), 40);
            await s.JobAsync("IN2", Line[0], Down[1][4]);
            await s.RunAsync(() => false, 10);
            var w = co.WaitsSnapshot().GetValueOrDefault("IN2");
            check(store.Get("IN2")!.Status == JobStatus.New && w is { Code: TaskWait.Duplicate }, $"同一入口有解绑了还没处理完的取货单：后来的不派，提示重复（{Text(w)}，{store.Get("IN2")!.Status}）");
            await co.CancelJobAsync("IN1", 0, false, "人工取消");
            check(await s.RunAsync(() => store.Get("IN2")!.Status == JobStatus.Dispatched, 40), "那一张取消以后：自动派车");
        },
        // 送货路上出口来了货：不进层间线，去空货位等；清空后自动接着送
        async () =>
        {
            await using var s = await Site.CreateAsync([Up[0][0]]);
            await s.AddAsync(1, Up[0][1]);
            s.Stations = StationState.Ready;
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("OUT", Up[0][0], Line[0]);
            await s.RunAsync(() => store.Get("OUT")!.Status == JobStatus.Dispatched && s.Cell(1) == Up[0][0] && s.Idle(1), 40);
            await s.PickedUpAsync(1, "OUT");
            bool left = await s.RunAsync(() => Row(0, 8).Contains(s.Cell(1)), 40);   // 已经出发，还在外面的轨道上
            s.Stations = StationState.Goods;
            bool entered = false;
            TaskWait? hint = null;
            await s.RunAsync(() => { entered |= Line.Contains(s.Cell(1)); hint ??= co.WaitsSnapshot().GetValueOrDefault("OUT"); return co.IsHolding("OUT") && s.Idle(1) && Storage.Contains(s.Cell(1)); }, 80);
            check(left && !entered && co.IsHolding("OUT") && Storage.Contains(s.Cell(1)) && hint is { Code: TaskWait.PortGoods }, $"送货路上出口来了货：没进层间线，去空货位等，写明出口有货（车1 在 {s.Cell(1)}，{Text(hint)}）");
            await s.RunAsync(() => { entered |= Line.Contains(s.Cell(1)); return false; }, 20);
            s.Stations = StationState.Ready;
            check(await s.RunAsync(() => s.Cell(1) == Line[0] && s.Idle(1), 80) && !entered, $"出口清空：自动接着送进去（车1 在 {s.Cell(1)}）");
        },
        // 去取货路上入口变得不能取：在外面等，不解绑、不停在口对着的格；好了自动进去
        async () =>
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(1, 4));
            s.Stations = StationState.Ready;
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("IN", Line[0], Down[0][4]);
            await s.RunAsync(() => store.Get("IN")!.Status == JobStatus.Dispatched, 20);
            long claim = store.Get("IN")!.ClaimVersion;
            s.Stations = StationState.Empty;
            bool entered = false;
            await s.RunAsync(() => { entered |= Line.Contains(s.Cell(1)); return false; }, 60);
            var w = co.WaitsSnapshot().GetValueOrDefault("IN");
            check(!entered && s.Cell(1) != At(7, 4) && w is { Code: TaskWait.PortEmpty } && store.Get("IN") is { Status: JobStatus.Dispatched, ClaimedBy: 1 } j && j.ClaimVersion == claim,
                $"去取货路上入口没货了：停在外面等，不停在口对着的格，不解绑，提示原因（车1 在 {s.Cell(1)}，{Text(w)}，{store.Get("IN")!.Status}）");
            s.Stations = StationState.Ready;
            check(await s.RunAsync(() => s.Cell(1) == Line[0] && s.Idle(1), 40) && store.Get("IN")!.ClaimVersion == claim, $"入口好了：自动进去取，还是原来那次派车（车1 在 {s.Cell(1)}）");
        },
        // 还没有检测结果：不进，也不先跑去空货位；有结果了马上进
        async () =>
        {
            await using var s = await Site.CreateAsync([Up[0][0]]);
            await s.AddAsync(1, Up[0][1]);
            s.Stations = StationState.Ready;
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("OUT", Up[0][0], Line[0]);
            await s.RunAsync(() => store.Get("OUT")!.Status == JobStatus.Dispatched && s.Cell(1) == Up[0][0] && s.Idle(1), 40);
            await s.PickedUpAsync(1, "OUT");
            await s.RunAsync(() => Row(0, 8).Contains(s.Cell(1)), 40);
            s.Stations = null;   // 不再报结果
            co.SetStations(new Dictionary<(string, bool), StationState>(), 0);
            bool entered = false;
            await s.RunAsync(() => { entered |= Line.Contains(s.Cell(1)); return false; }, 40);
            check(!entered && !co.IsHolding("OUT") && Row(0, 8).Contains(s.Cell(1)) && s.Cell(1) != At(7, 4), $"检测没有结果：停在外面等，不进层间线，也不绕去空货位（车1 在 {s.Cell(1)}）");
            s.Stations = StationState.Ready;
            check(await s.RunAsync(() => s.Cell(1) == Line[0] && s.Idle(1), 40), $"有结果了：接着送进去（车1 在 {s.Cell(1)}）");
        },
        // 等站台的车挡住别人的路：叫它让开，让完回来接着等；人工移车不受站台限制
        async () =>
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(1, 4));
            s.Stations = StationState.Ready;
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("IN", Line[0], Down[0][4]);
            await s.RunAsync(() => store.Get("IN")!.Status == JobStatus.Dispatched, 20);
            s.Stations = StationState.Empty;
            await s.RunAsync(() => false, 40);
            int wait = s.Cell(1);
            await s.AddAsync(2, At(0, 4));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, Line2[0], requestId: "M");
            bool passed = await s.RunAsync(() => s.Cell(2) == Line2[0], 80);
            check(passed && store.Get("IN") is { ClaimedBy: 1, Status: JobStatus.Dispatched }, $"等站台的车挡在路上（{wait}）：叫它让开，别的车过得去，它的单不放回（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）");
            s.Stations = StationState.Ready;
            check(await s.RunAsync(() => s.Cell(1) == Line[0] && s.Idle(1), 80), $"站台好了：它照样进去取（车1 在 {s.Cell(1)}）");
        },
        // 车已经进了层间线，路线没了要重新提交：不再看站台，接着放
        async () =>
        {
            await using var s = await Site.CreateAsync([Up[0][0]]);
            await s.AddAsync(1, Up[0][1]);
            s.Stations = StationState.Ready;
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("OUT", Up[0][0], Line[0]);
            await s.RunAsync(() => store.Get("OUT")!.Status == JobStatus.Dispatched && s.Cell(1) == Up[0][0] && s.Idle(1), 40);
            await s.PickedUpAsync(1, "OUT");
            await s.RunAsync(() => s.Cell(1) == Line[1], 60);
            s.Stations = StationState.Goods;   // 自己驮的货已经挡住了检测
            s.Hold.Add(1);
            await s.RegisterAsync(1, Line[1]);   // 同重启后按停的格登记：原来的路线没了
            s.Hold.Remove(1);
            bool left = false;
            await s.RunAsync(() => { left |= !Line.Contains(s.Cell(1)); return s.Cell(1) == Line[0] && s.Idle(1) && !co.IsHolding("OUT"); }, 40);
            check(!left && s.Cell(1) == Line[0] && store.Get("OUT") is { Status: JobStatus.PickedUp, ClaimedBy: 1 }, $"已经在层间线里：不再看站台，接着开到站台放货，不退出来（车1 在 {s.Cell(1)}，{Text(co.WaitsSnapshot().GetValueOrDefault("OUT"))}）");
        },
    ];

    private static IEnumerable<Func<Task>> WaitCases(Action<bool, string> check) =>
    [
        // 两头通的通道，一头是走不了的车、一头是货：空车进得去，驮上货出不来
        async () =>
        {
            await using var s = await Site.CreateAsync([Down[0][2], Down[0][0]], through: true);
            await s.AddAsync(1, At(4, 4));
            await s.AddAsync(9, Down[0][4]);
            s.Break(9);
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("OUT", Down[0][2], Line[0]);
            await s.RunAsync(() => false, 10);
            var w = co.WaitsSnapshot().GetValueOrDefault("OUT");
            check(store.Get("OUT")!.Status == JobStatus.New && w is { Code: TaskWait.CarFault, RmsId: 9 }, $"取货通道一头是故障车、一头是货：不派，提示是哪台车挡着（{Text(w)}，{store.Get("OUT")!.Status}）");
        },
        // 送货途中里侧的货没了、又没有单要来
        async () =>
        {
            await using var s = await Site.CreateAsync([Down[0][4]]);
            await s.AddAsync(1, Line[1]);
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("OUTER", Line[1], Down[0][3]);
            await s.RunAsync(() => store.Get("OUTER")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
            await s.PickedUpAsync(1, "OUTER");
            await s.RunAsync(() => s.Cell(1) == At(6, 4), 40);
            await s.Runtime.SetGoodsStateAsync(Down[0][4], false);
            await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)), 60);
            await s.RunAsync(() => false, 10);
            var w = co.WaitsSnapshot().GetValueOrDefault("OUTER");
            check(co.IsHolding("OUTER") && !Down[0].Contains(s.Cell(1)) && w is { Code: TaskWait.Hole } && w.Cell == Down[0][4], $"送货途中里侧变空：不去堵死里侧，去空货位等，提示哪个里侧没货（车1 在 {s.Cell(1)}，{Text(w)}）");
            await s.Runtime.SetGoodsStateAsync(Down[0][4], true);
            check(await s.RunAsync(() => s.Cell(1) == Down[0][3] && s.Idle(1), 60), $"里侧改成有货以后：自动接着送（车1 在 {s.Cell(1)}）");
            await s.Runtime.SetGoodsStateAsync(Down[0][4], false);
            await s.RunAsync(() => false, 5);
            check(s.Cell(1) == Down[0][3] && !co.IsHolding("OUTER"), "已经到了终点、开始放货：照常放");
        },
        // 没有空货位在轨道上等，唯一的空货位被隔离；解除隔离以后马上挪进去
        async () =>
        {
            await using var s = await Site.CreateAsync(Storage.Except(Down[0]).Except([Down[1][0]]));
            await s.AddAsync(1, Line[1]);
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineCell(Down[1][0], "测试"));
            var (store, co) = s.StartDispatch(null);
            s.ReportIdle = true;
            await s.JobAsync("IN", Line[1], Down[0][4]);
            await s.RunAsync(() => store.Get("IN")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
            await s.PickedUpAsync(1, "IN");
            foreach (int c in Down[0]) await s.Runtime.SetGoodsStateAsync(c, true);
            await s.RunAsync(() => co.IsHolding("IN") && s.Idle(1) && Row(0, 8).Contains(s.Cell(1)), 60);
            await s.RunAsync(() => false, 10);
            int at = s.Cell(1);
            await s.Runtime.ManualAsync(new ManualCommand.ReleaseQuarantine(Down[1][0]));
            check(await s.RunAsync(() => s.Cell(1) == Down[1][0] && s.Idle(1), 40), $"唯一的空货位解除隔离：轨道上驮着货等的车马上挪进去（{at} → {s.Cell(1)}）");
        },
        // 去空货位等，前两次提交临时被拒：场上没变化也接着试
        async () =>
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, Line[1]);
            int refused = 0;
            var (store, co) = s.StartDispatch(null, refuse: r => r.RequestId.Contains(":W") && refused < 2 ? new SubmitOutcome(SubmitStatus.Rejected, $"测试：暂时不接 {++refused}") : null);
            s.ReportIdle = true;
            await s.JobAsync("IN", Line[1], Down[0][3]);
            await s.RunAsync(() => store.Get("IN")!.Status == JobStatus.Dispatched && s.Idle(1), 20);
            await s.PickedUpAsync(1, "IN");   // 里侧空着，不能放
            bool away = await s.RunAsync(() => s.Idle(1) && Storage.Contains(s.Cell(1)), 40);
            check(refused == 2 && away && co.IsHolding("IN"), $"去空货位等、前 {refused} 次临时被拒：下一拍接着试，不停在层间线里（车1 在 {s.Cell(1)}）");
        },
        // 提交被拒的不占入出库轮次
        async () =>
        {
            await using var s = await Site.CreateAsync([Up[1][0]]);
            await s.AddAsync(1, At(4, 4));
            int refused = 0;
            var (store, _) = s.StartDispatch(null, ratio: (1, 1, 1), refuse: r => r.JobId == "IN" && refused++ == 0 ? new SubmitOutcome(SubmitStatus.Rejected, "测试：拒一次") : null);
            await s.JobAsync("IN", Line2[1], Down[0][4]);
            await s.JobAsync("OUT", Up[1][0], Line[1]);
            await s.RunAsync(() => store.All().Any(j => j is { Kind: IntentKind.Transport, Status: JobStatus.Dispatched }), 30);
            check(refused > 0 && store.Get("IN")!.Status == JobStatus.Dispatched, $"入库那单提交被拒：不算轮过，下一轮还是先派它（派了 {store.All().FirstOrDefault(j => j is { Kind: IntentKind.Transport, Status: JobStatus.Dispatched })?.JobId}）");
        },
        // 排队的请求在内核里查不到
        async () =>
        {
            await using var s = await Site.CreateAsync([Up[1][0]]);
            await s.AddAsync(1, At(4, 4));
            s.Wrap = QueuedLostHook.Of;
            var (store, _) = s.StartDispatch(null);
            await s.JobAsync("OUT", Up[1][0], Line[1]);
            await s.RunAsync(() => store.Get("OUT")!.Status == JobStatus.Queued, 5);
            check(await s.RunAsync(() => store.Get("OUT") is { Status: JobStatus.Dispatched, ClaimVersion: 2 }, 20), $"排队的请求在内核里查不到：收尾后重新派，不一直排着（{store.Get("OUT")!.Status}，认领 {store.Get("OUT")!.ClaimVersion} 次）");
        },
        // 车的数据写不进库、要乘的提升机还有没完成的任务组：任务上写明，没有任务的写在车上
        async () =>
        {
            var db = KernelTests.FlakyStore.Create(out var port);
            await using var s = await Site.CreateAsync([Up[1][0]], store: port);
            await s.AddAsync(1, At(8, 4));
            await s.AddAsync(2, Down[2][2]);
            var (store, co) = s.StartDispatch(null);
            await s.JobAsync("OUT", Up[1][0], Line[1]);
            await s.RunAsync(() => store.Get("OUT")!.Status == JobStatus.Dispatched, 10);
            int car = store.Get("OUT")!.ClaimedBy!.Value, other = 3 - car;
            db.Fault = (_, r) => r == car ? Task.FromException(new TimeoutException("测试：库写不进")) : null;
            await s.RunAsync(() => s.Car(car).Freeze == StoreFreeze.PersistFault, 10);
            await s.RunAsync(() => false, 2);
            var saving = co.WaitsSnapshot().GetValueOrDefault("OUT");
            db.Fault = null;
            await s.RunAsync(() => s.Car(car).Freeze is null, 10);
            s.BlockedLift = r => 7;
            await s.RunAsync(() => false, 1);
            var (lift, idle) = (co.WaitsSnapshot().GetValueOrDefault("OUT"), co.CarWaitsSnapshot().GetValueOrDefault(other));
            s.BlockedLift = null;
            await s.RunAsync(() => false, 2);
            check(saving is { Code: TaskWait.Saving } && saving.RmsId == car && lift is { Code: TaskWait.LiftBusy } && lift.RmsId == car && idle is { Code: TaskWait.LiftBusy } && idle.RmsId == other && co.CarWaitsSnapshot().GetValueOrDefault(other)?.Code != TaskWait.LiftBusy,
                $"车停着的原因当场写明，原因没了提示就没了（写库 {Text(saving)}；提升机 {Text(lift)}；没有任务的车 {Text(idle)}）");
        },
    ];

    /// <summary>人工解绑、重新派车：先不派给原来那台车，本层没有别的车能做才用它。车 1 停在起点上，离得最近</summary>
    private static IEnumerable<Func<Task>> UnbindCases(Action<bool, string> check)
    {
        int from = Up[0][0], to = Down[0][4];
        // 车 1 开到起点后转人工；others = 这时候才来的别的车
        async Task<(Site S, InMemoryJobStore Store, DispatchCoordinator Co)> HeldAsync(ChargingConfig? charging = null, params (int Id, int Cell)[] others)
        {
            var s = await Site.CreateAsync([from, Up[1][0], Up[2][0]]);
            await s.AddAsync(1, At(2, 4));
            var (store, co) = s.StartDispatch(charging);
            s.ReportIdle = true;
            await s.JobAsync("J", from, to);
            await s.RunAsync(() => store.Get("J")!.Status == JobStatus.Dispatched && s.Cell(1) == from && s.Idle(1), 40);
            await co.HoldForManualAsync("J", 0, "测试", alarm: false);
            foreach (var (id, cell) in others) await s.AddAsync(id, cell);
            return (s, store, co);
        }
        // 车 2 正在做别的单：停在它的起点上取货
        async Task<(Site S, InMemoryJobStore Store, DispatchCoordinator Co)> OtherBusyAsync()
        {
            var x = await HeldAsync(null, (2, At(6, 4)));
            await x.S.JobAsync("K", Up[1][0], Down[1][4]);
            await x.S.RunAsync(() => x.Store.Get("K") is { Status: JobStatus.Dispatched, ClaimedBy: 2 } && x.S.Cell(2) == Up[1][0], 40);
            check(await x.Co.UnbindAsync("J", 0, redispatch: true) is null, "解绑，重新派车");
            await x.S.RunAsync(() => false, 15);
            return x;
        }
        string At1(JobRecord j) => $"{j.JobId} {j.Status} 车{j.ClaimedBy}";
        return
        [
            async () =>
            {
                var (s, store, co) = await HeldAsync(null, (2, At(6, 4)));
                await using var _ = s;
                await co.UnbindAsync("J", 0, redispatch: true);
                await s.RunAsync(() => store.Get("J")!.Status == JobStatus.Dispatched, 30);
                bool other = store.Get("J")!.ClaimedBy == 2;
                await s.RunAsync(() => s.Cell(2) == from && s.Idle(2), 60);
                check(other && s.Cell(2) == from && s.Cell(1) != from, $"解绑重新派车，本层有别的空车：派别的车，原来的车让开起点（{At1(store.Get("J")!)}）");
            },
            // 先只解绑，再点重新派车：一样
            async () =>
            {
                var (s, store, co) = await HeldAsync(null, (2, At(6, 4)));
                await using var _ = s;
                await co.UnbindAsync("J", 0, redispatch: false);
                await s.RunAsync(() => false, 3);
                await co.UnbindAsync("J", 0, redispatch: true);
                await s.RunAsync(() => store.Get("J")!.Status == JobStatus.Dispatched, 30);
                check(store.Get("J")!.ClaimedBy == 2, $"先只解绑、再点重新派车：也先不派原来的车（{At1(store.Get("J")!)}）");
            },
            async () =>
            {
                var (s, store, co) = await OtherBusyAsync();
                await using var _ = s;
                var w = co.WaitsSnapshot().GetValueOrDefault("J");
                check(store.Get("J")!.Status == JobStatus.New && w is { Code: "vehicle.unbound", RmsId: 1 }, $"本层别的车在忙：等它，不派回原来的车，任务上提示原因（{At1(store.Get("J")!)}，{Text(w)}）");
                await s.JobAsync("L", Up[2][0], Down[2][4]);
                await s.RunAsync(() => store.Get("L")!.Status == JobStatus.Dispatched, 20);
                check(store.Get("L")!.ClaimedBy == 1 && store.Get("J")!.Status == JobStatus.New, $"原来的车照常做别的单（{At1(store.Get("L")!)}，{At1(store.Get("J")!)}）");
                await co.CancelJobAsync("K", 0, false, "测试");
                await s.RunAsync(() => store.Get("J")!.Status == JobStatus.Dispatched, 60);
                await s.RunAsync(() => false, 2);   // 提示下一拍才刷新
                check(store.Get("J")!.ClaimedBy == 2 && co.WaitsSnapshot().GetValueOrDefault("J") is not { Code: "vehicle.unbound" }, $"别的车忙完了：派给它，提示没了（{At1(store.Get("J")!)}）");
            },
            async () =>
            {
                var (s, store, co) = await OtherBusyAsync();
                await using var _ = s;
                bool waited = store.Get("J")!.Status == JobStatus.New;
                s.Lose(2);
                await s.RunAsync(() => store.Get("J")!.Status == JobStatus.Dispatched, 90);
                check(waited && store.Get("J")!.ClaimedBy == 1, $"等着的那台车断线了、本层没有别的车：派回原来的车（{At1(store.Get("J")!)}）");
            },
            async () =>
            {
                var (s, store, co) = await HeldAsync();
                await using var _ = s;
                await co.UnbindAsync("J", 0, redispatch: true);
                await s.RunAsync(() => store.Get("J")!.Status == JobStatus.Dispatched, 5);
                check(store.Get("J") is { Status: JobStatus.Dispatched, ClaimedBy: 1 }, $"本层只有原来的车：照样派给它（{At1(store.Get("J")!)}）");
            },
            async () =>
            {
                var (s, store, co) = await HeldAsync(new ChargingConfig(Enabled: true), (2, At(6, 4)));
                await using var _ = s;
                s.Soc[2] = 25;
                await s.RunAsync(() => false, 2);
                await co.UnbindAsync("J", 0, redispatch: true);
                await s.RunAsync(() => store.Get("J")!.Status == JobStatus.Dispatched, 10);
                check(store.Get("J")!.ClaimedBy == 1, $"别的车电量低、接不了单：照样派给原来的车（{At1(store.Get("J")!)}）");
            },
            // 派出去就不再记：同一个任务号以后再用，不受上次解绑影响
            async () =>
            {
                var (s, store, co) = await OtherBusyAsync();
                await using var _ = s;
                bool waited = store.Get("J")!.Status == JobStatus.New;
                await co.CancelJobAsync("J", 0, false, "测试");
                await s.RunAsync(() => false, 3);
                await s.JobAsync("J", from, to);
                await s.RunAsync(() => store.Get("J")!.Status == JobStatus.Dispatched, 20);
                check(waited && store.Get("J")!.ClaimedBy == 1, $"取消以后同一个任务号再下：不再避开原来的车（{At1(store.Get("J")!)}）");
            },
        ];
    }

    private static IEnumerable<Func<Task>> PutBackCases(Action<bool, string> check) =>
    [
        // 叫过让位、没走成又停在原来那一格
        async () =>
        {
            await using var s = await Site.CreateAsync([Down[0][4]]);
            await s.AddAsync(2, Down[0][4]);
            s.Soc[2] = 25;   // 自己不接单
            s.ReportIdle = true;
            s.Hold.Add(2);
            var (store, _) = s.StartDispatch(new ChargingConfig(Enabled: true));
            await s.JobAsync("OUT", Down[0][4], Line[1]);
            bool asked = await s.RunAsync(() => store.All().Any(j => j.Kind == IntentKind.Relocation && j.Status == JobStatus.Dispatched), 20);
            await s.RegisterAsync(2, Down[0][4]);   // 路上出错，按原来的格登记，让位的路线没了
            s.Hold.Remove(2);
            bool left = await s.RunAsync(() => !Down[0].Contains(s.Cell(2)) && s.Idle(2), 60);
            check(asked && left, $"让位没走成、还停在原来那一格：再叫一次，让开起点（车2 在 {s.Cell(2)}，叫了 {store.All().Count(j => j.Kind == IntentKind.Relocation)} 次）");
        },
        // 堵死放回：挡路的有故障车、也有空闲车，空闲的都要叫；停点避开被堵的那段路
        async () =>
        {
            async Task<(int Cell, string Log)> RunAsync(IReadOnlySet<int> way)
            {
                await using var s = await Site.CreateAsync([Down[0][4]]);
                await s.AddAsync(1, At(7, 4));
                await s.AddAsync(9, Up[2][0]);
                s.Break(9);
                await s.AddAsync(2, Up[1][0]);
                s.Soc[2] = 25;
                IReadOnlyList<JamReport> jam = [];
                var (store, co) = s.StartDispatch(new ChargingConfig(Enabled: true), jams: () => { var x = jam; jam = []; return x; });
                s.Hold.Add(1);
                await s.JobAsync("OUT", Down[0][4], Line[1]);
                await s.RunAsync(() => store.Get("OUT")!.Status == JobStatus.Dispatched, 10);
                jam = [new JamReport([1], [9, 2], Swap: false, new Dictionary<int, IReadOnlySet<int>> { [1] = way })];
                s.Hold.Remove(1);   // 放回以后它停下来
                await s.RunAsync(() => !Up[1].Contains(s.Cell(2)) && s.Idle(2), 40);
                return (s.Cell(2), string.Join("；", co.AlarmsSnapshot().Where(a => a.Contains("OUT")).TakeLast(3)));
            }
            var (free, log) = await RunAsync(new HashSet<int>());
            check(!Up[1].Contains(free), $"堵死放回：挡路的第一台是故障车、第二台空闲：叫空闲的那台让开（车2 在 {free}；{log}）");
            var lane = Down.Concat(Up).FirstOrDefault(l => l.Contains(free)) ?? [free];
            var (away, _) = await RunAsync(lane.ToHashSet());
            check(!Up[1].Contains(away) && !lane.Contains(away), $"叫它让开时，停点避开被堵的那段路（{free} → {away}）");
        },
        // 去充电的车被堵死放回：也叫挡路的空闲车
        async () =>
        {
            await using var s = await Site.CreateAsync([], charger: Charger);
            await s.AddAsync(1, At(1, 4));
            await s.AddAsync(2, Up[1][0]);
            s.Soc[1] = 15;
            s.Hold.Add(1);
            IReadOnlyList<JamReport> jam = [];
            var (store, co) = s.StartDispatch(new ChargingConfig(Enabled: true, EvalPeriodSeconds: 0.1, CooldownTicks: 1), jams: () => { var x = jam; jam = []; return x; });
            await s.PlanAsync([], []);
            await s.RunAsync(() => store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.Dispatched), 20);
            jam = [new JamReport([1], [2], Swap: false)];
            s.Hold.Remove(1);   // 放回以后它停下来
            await s.RunAsync(() => !Up[1].Contains(s.Cell(2)) && s.Idle(2), 40);
            check(!Up[1].Contains(s.Cell(2)), $"去充电的路被堵死：叫挡路的空闲车让开（车2 在 {s.Cell(2)}）");
            check(s.Alarms(co, "去充电的路被车 2 堵死") == 1 && s.Alarms(co, "去取货的路") == 0, "放回的原因按单子种类写：去充电的不写成去取货");
        },
        // 两台坏车一起挡着，只修好一台：还不能放开
        () =>
        {
            VehicleView Car(int id, int cell, VehicleState state) => new(id, "m", state, new Pose(1, cell, TravelAxis.Main), null, -1, -1, [cell], null, 0, 0);
            SiteSnapshot Snap(VehicleState eight, VehicleState nine) => new(0, SiteRunState.Running, [Car(1, 0, VehicleState.Idle), Car(8, 5, eight), Car(9, 6, nine)], [], [], [], []);
            var map = new SiteMap(20, 1, Enumerable.Range(0, 20).Select(i => new CellMeta(i, i, 0, CellType.Road)).ToArray());
            var g = new PutBackGuard();
            bool Barred(VehicleState eight, VehicleState nine) { g.Refresh(Snap(eight, nine), _ => false); return g.Barred("J") is not null; }
            g.Add("J", 1, [8, 9], Snap(VehicleState.Fault, VehicleState.Offline), new HashSet<int> { 4, 5, 6 }, new LaneOrder(map));
            bool one = Barred(VehicleState.Idle, VehicleState.Offline), both = Barred(VehicleState.Idle, VehicleState.Idle);
            check(one && !both, "两台坏车一起挡着：只修好一台不放开，都好了才放开");
            return Task.CompletedTask;
        },
        // 软单向第一次下发出错
        async () =>
        {
            await using var s = await Site.CreateAsync([]);
            await s.AddAsync(1, At(4, 4));
            int sent = 0;
            var (_, _) = s.StartDispatch(null, boom: (m, _) => m == nameof(IMoveGateway.SetOneWayAsync) && ++sent == 1);
            await s.JobAsync("X", Down[2][4], Line[1]);
            await s.RunAsync(() => { Thread.Sleep(1); return sent >= 2; }, 200);
            check(sent == 2, $"软单向第一次下发出错：下一次统计时再下发（下发 {sent} 次）");
        },
    ];
}

static partial class KernelTests
{
    /// <summary>第 2 层只许 1 台车，被一台离线的占着；它停用以后不算本层的车，马上派车过去，不等兜底间隔</summary>
    public static async Task MaintenanceAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync(cap: 1);
        await s.Runtime.ManualAsync(new ManualCommand.ExitMaintenance(3, "测试"));
        s.Vehicles.Report(3, 2, World.Cell(2, 190));
        s.Vehicles.Connect(3, false);
        await s.AddJobAsync("A");
        await s.TickAsync(() => s.Coordinator.ReportsSnapshot().Any(r => r.Dispatch?.Skipped.Any(k => k is { JobId: "A", Reason: SkipReason.LayerFull }) == true));
        await s.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(3, "检修", "测试"));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await s.TickAsync(() => s.Store.Get("A")!.Status == JobStatus.Dispatched);
        check(watch.ElapsedMilliseconds < 3000, $"占着名额的离线车停用：马上派车过去（{watch.ElapsedMilliseconds} 毫秒，兜底间隔是 6000）");
    }
}
