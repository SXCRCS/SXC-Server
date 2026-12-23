using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
using Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>真实内核 + 派车执行器 + 内存作业库：上限从快照、派车、提交整条链路都生效。1、2 号车在第 1 层，3 号车停在第 2 层维护。</summary>
static class KernelTests
{
    /// <summary>提升机格在主通道中间：同层的路绕开它，没有别的路就不走；换层照常乘梯</summary>
    private static async Task LiftCellAsync(Action<bool, string> check)
    {
        const int w = 5;
        foreach (bool detour in new[] { true, false })
        {
            int h = detour ? 2 : 1, lift = 2;
            var map = new SiteMap(w, h, Enumerable.Range(0, 2 * w * h).Select(i => new CellMeta(i, i % (w * h) % w, i % (w * h) / w, CellType.Road)).ToArray(), Layers: [1, 2],
                Facilities: [new FacilityResource(ResourceKind.Lift, 1, "L1", [new(1, lift), new(2, lift)], LiftSecPerLayer: 5, LiftFixedSec: 10)]) { TickMs = 100 };
            var io = new FakeVehicles();
            var model = new FourWayModelAdapter("m");
            await using var rt = new SiteRuntime(map, [model], io, io, new SystemClock());
            await rt.RegisterVehicleAsync(1, "m", new Pose(1, 0, TravelAxis.Main));
            io.Report(1, 1, 0);
            var ctx = new MotionContext(TravelAxis.Main, HeightState.Low, LoadState.Empty, true, 1);
            var trial = new SnapshotTrialPlanner(map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, World.Snap(DateTime.UtcNow, [World.Car(1, 1) with { Pose = new Pose(1, 0, TravelAxis.Main) }], []) with { BuildId = map.BuildId });
            var table = new StaticReachTable(map, new PowerTable(), true);
            var est = (trial.Plan(1, new Pose(1, 0, TravelAxis.Main), new PoseGoal(1, 4), ctx, 0, new SearchLimit(50000)).Status, table.Query(model, new Pose(1, 0, TravelAxis.Main), new PoseGoal(1, 4), ctx, 0, 100).Status);
            var same = await rt.SubmitMoveAsync(MoveAdmission.Manual, 1, 4);
            io.Routes.TryGetValue(1, out var route);
            if (detour)
                check(route is not null && route.Poses.All(p => p.CellIdx != lift) && route.Poses[^1].CellIdx == 4 && est == (TrialStatus.Ok, TrialStatus.Ok), "同层走车：绕开提升机格");
            else
            {
                check(route is null && est == (TrialStatus.Infeasible, TrialStatus.Infeasible), $"同层走车：只有穿过提升机格一条路时不走（{same}）");
                var up = await rt.SubmitMoveAsync(MoveAdmission.Manual, 1, map.GlobalOf(2, 4));
                check(up.Accepted && io.Routes[1].Poses.Any(p => p.CellIdx == lift) && io.Routes[1].Poses[^1].CellIdx == map.GlobalOf(2, 4)
                    && table.Query(model, new Pose(1, 0, TravelAxis.Main), new PoseGoal(2, map.GlobalOf(2, 4)), ctx, 0, 100).Status == TrialStatus.Ok, "换层：照常开进提升机格乘梯，出来后接着走");
            }
        }
    }

    /// <summary>认领以后没走完提交（写库失败、提交前出错），不能把车和单锁死；充电位全被占时，电量够的车照常派</summary>
    private static async Task SubmitAsync(Action<bool, string> check)
    {
        var failed = new List<string>();
        Func<Task>[] cases =
        [
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null);
            int tries = 0;
            s.Jobs.LoseWrite = to => to == JobStatus.Dispatched && tries++ == 0;
            await s.AddJobAsync("A");
            await s.TickAsync(() => s.Store.Get("A")!.Status == JobStatus.Dispatched);
            check(tries == 2 && s.Store.Get("A")!.ClaimVersion == 1, "真实内核：车已出发、作业状态没写进库：下一拍补上，不会一直停在已认领");
        },
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null);
            s.Jobs.BreakAfterClaim = true;
            await s.AddJobAsync("A");
            await s.TickAsync(() => s.Store.Get("A")!.Status == JobStatus.Dispatched, ignoreErrors: true);
            check(s.Store.Get("A")!.ClaimVersion == 2, "真实内核：认领后、提交前出错：收回认领，重新派出");
        },
        // 1 号车电量 25，停在唯一的桩上充电；2 号车满电
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 100)), charging: new ChargingConfig(Enabled: true, MaxQueueLength: 0));
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService));
            s.Telemetry.Report(2, 100, DateTime.UtcNow, 2);
            await s.AddJobAsync("A");
            await s.TickAsync(() => s.Store.Get("A")!.ClaimedBy == 2);
            check(true, "真实内核：充电位全被占着，满电的车照常派出");
        },
        // 唯一的桩停用：电量到工作电量（60%）的车照常派，不够的不派
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 60)), charging: new ChargingConfig(Enabled: true, MaxQueueLength: 0, IdleWaitLowSec: 9999));
            s.Telemetry.Report(1, 50, DateTime.UtcNow, 2);
            s.Telemetry.Report(2, 59, DateTime.UtcNow, 2);
            await s.DisableAsync(new ChargerConfig("C1", 1, World.Cell(1, 60)));
            await s.AddJobAsync("A");
            await s.TickAsync(() => s.Coordinator.ReportsSnapshot().Any(r => r.Dispatch?.Skipped.Any(k => k is { JobId: "A", Reason: SkipReason.EnergyInsufficient }) == true));
            check(s.Store.Get("A")!.Status == JobStatus.New, "真实内核：充电位都停用，电量 60% 以下的车不派");
            s.Telemetry.Report(2, 61, DateTime.UtcNow, 3);
            s.Coordinator.MarkDirty();
            await s.TickAsync(() => s.Store.Get("A")!.ClaimedBy == 2);
            check(true, "真实内核：充电位都停用，电量 60% 以上的车继续派");
        },
        // 让位的车到位时正好暂停派车
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null);
            await s.TickAsync(() => s.Coordinator.Recovered);
            await s.Store.AddAsync(new JobRecord { JobId = "YLD-1-1-1", Kind = IntentKind.Relocation, Pickup = new PoseGoal(1, World.Cell(1, 100)), Dropoff = new PoseGoal(1, World.Cell(1, 100)), OrderTimeUtc = DateTime.UtcNow });
            var claim = await s.Store.TryClaimAsync("YLD-1-1-1", 1, 1, 0);
            var sent = await s.Runtime.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, "h", 1), 1, World.Cell(1, 100), jobId: "YLD-1-1-1", requestId: claim.RequestId, claimVersion: 1);
            await s.Store.TransitionAsync("YLD-1-1-1", 1, JobStatus.Claimed, JobStatus.Dispatched, 0);
            s.Coordinator.DispatchPaused = true;
            if (sent.RouteId is { } r) s.Vehicles.Finish(1, r);
            await s.TickAsync(() => s.Store.Get("YLD-1-1-1")!.Status == JobStatus.Completed);
            check(true, "真实内核：暂停派车时，已经到位的让位作业照样结束，不占着车");
        },
        ];
        await Task.WhenAll(cases.Select(async run => { try { await run(); } catch (Exception ex) { lock (failed) failed.Add(ex.Message); } }));
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed));
    }

    /// <summary>一条直道、一台车的真实内核：库短暂写不进、路上改两次目的地</summary>
    private static async Task RouteAsync(Action<bool, string> check)
    {
        var map = new SiteMap(20, 1, Enumerable.Range(0, 20).Select(i => new CellMeta(i, i, 0, CellType.Road)).ToArray(), Layers: [1]) { TickMs = 100 };
        async Task<(SiteRuntime Rt, FakeVehicles Io, FlakyStore Store)> StartAsync()
        {
            var io = new FakeVehicles();
            var store = FlakyStore.Create(out var port);
            var rt = new SiteRuntime(map, [new FourWayModelAdapter("m")], io, io, new SystemClock(), port);
            await rt.RegisterVehicleAsync(1, "m", new Pose(1, 0, TravelAxis.Main));
            io.Report(1, 1, 0);
            return (rt, io, store);
        }
        // 提交、车回"收到"、内核放行
        async Task<MoveResult> GoAsync(SiteRuntime rt, FakeVehicles io, int goal, string id)
        {
            var r = await rt.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, id, 1), 1, goal, jobId: "J", requestId: id, claimVersion: 1);
            if (r.RouteId is { } route) io.Accept(1, route);
            await rt.PumpAsync();
            return r;
        }
        var failed = new List<string>();
        void Check(bool ok, string what) { try { check(ok, what); } catch (Exception ex) { failed.Add(ex.Message); } }

        {
            var (rt, io, store) = await StartAsync();
            await using var _ = rt;
            var sent = await GoAsync(rt, io, 3, "R1");
            for (int c = 1; c <= 3; c++) io.Report(1, 1, c);
            await rt.QueryAsync();
            store.Broken = true;
            io.Finish(1, sent.RouteId!);
            await rt.QueryAsync();
            store.Broken = false;
            await rt.PumpAsync();
            var end = (await rt.QueryRequestsAsync(["R1"]))["R1"];
            Check(end.Outcome == RequestOutcome.Completed && !(await rt.QueryAsync()).Alarms.Any(a => a.Message.Contains("没有声明结局")), $"真实内核：走完那一刻库写不进，请求仍记为已完成（{end.Outcome}）");
        }
        {
            var (rt, io, _) = await StartAsync();
            await using var __ = rt;
            await GoAsync(rt, io, 19, "R1");
            await GoAsync(rt, io, 18, "R2");
            var first = io.Routes[1];
            var third = await GoAsync(rt, io, 17, "R3");
            var last = io.Routes[1];
            Check(third.Accepted && first.Poses[0].CellIdx > 2 && last.Poses[0] == first.Poses[0] && Math.Abs(last.Reservations[0].FromTick - first.Reservations[0].FromTick) < 10,
                $"真实内核：车还在走旧路线时又改目的地，新路线从走到旧路线末端的时刻算起（{first.Reservations[0].FromTick} / {last.Reservations[0].FromTick}）");
        }
        {
            var (rt, io, store) = await StartAsync();
            await using var _ = rt;
            store.LateCommit = true;
            var lost = await GoAsync(rt, io, 3, "R1");
            store.ApplyLate();
            var again = await GoAsync(rt, io, 3, "R1");
            Check(lost.Outcome == CommitOutcome.PersistFailed && again.Accepted && !(await rt.QueryAsync()).Alarms.Any(a => a.Message.Contains("按已提交继续")), $"真实内核：写库超时、迟到才写成，重发的路线照常写库，不误判为已写成（{again.Message}）");
        }
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed));
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        await RouteAsync(check);
        await SubmitAsync(check);
        await LiftCellAsync(check);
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
            check(await s.Coordinator.CancelJobAsync(job!.JobId, 0, false, "测试") is { State: CancelJobState.Rejected } low && low.Reason.Contains("25%") && Of(2) is { Status: JobStatus.Dispatched },
                "取消充电作业：电量低于低电量线时不让取消，车接着去充");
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
            s.Telemetry.Report(2, 50, DateTime.UtcNow, 5);
            check((await s.Coordinator.CancelJobAsync(Of(2)!.JobId, 0, false, "测试")).State != CancelJobState.Rejected, "取消充电作业：电量够时可以取消");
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
        public required TelemetryStore Telemetry; public required List<string> Charges; public required FakeVehicles Vehicles; public required ChargeLog Jobs;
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
            return new Site { Runtime = rt, Coordinator = co, Builder = builder, Store = memory, Config = cfg, Telemetry = telemetry, Charges = charges, Vehicles = io, Jobs = store };
        }

        public async Task<(ManualResult? Result, IReadOnlyList<int> LowSoc, IReadOnlyList<int> Redirected)> DisableAsync(ChargerConfig c) =>
            await Coordinator.DisableChargerAsync(c, () => Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.ChargingPoint(c.CellIdx), "坏桩")),
                (await Runtime.QueryAsync()).NowTick, "坏桩");

        public Task AddJobAsync(string id) => Store.AddAsync(new JobRecord
        {
            JobId = id, Kind = IntentKind.Transport, Pickup = new PoseGoal(2, World.Cell(2, 60 + _n)), Dropoff = new PoseGoal(2, World.Cell(2, 80 + _n)),
            OrderTimeUtc = DateTime.UtcNow.AddSeconds(_n++),
        });

        public async Task TickAsync(Func<bool> done, bool ignoreErrors = false)
        {
            var limit = DateTime.UtcNow.AddSeconds(15);
            while (!done())
            {
                if (DateTime.UtcNow > limit)
                    throw new InvalidOperationException("15 秒内没有等到结果：" + string.Join(" / ", Store.All().Select(j => $"{j.JobId} {j.Status} 车{j.ClaimedBy}"))
                        + "；" + string.Join(" / ", Coordinator.AlarmsSnapshot()) + "；" + string.Join(" / ", Coordinator.ReportsSnapshot().SelectMany(r => r.Dispatch?.Skipped ?? []).Select(k => $"{k.JobId} {k.Reason} {k.Detail}").Distinct()));
                try { await Coordinator.TickAsync((await Runtime.QueryAsync()).NowTick); }
                catch (InvalidOperationException) when (ignoreErrors) { }
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync() => await Runtime.DisposeAsync();
    }

    /// <summary>内存作业库，另外记下充电的开始和结束；可以让一次写库失败、认领后读取出错</summary>
    private sealed class ChargeLog(InMemoryJobStore inner, List<string> log) : IJobStore
    {
        public Func<JobStatus, bool>? LoseWrite;   // 返回 true = 这次没写进库
        public bool BreakAfterClaim;
        private bool _broken;
        public Task AddAsync(JobRecord job) => inner.AddAsync(job);
        public IReadOnlyList<JobRecord> All() => inner.All();
        public JobRecord? Get(string jobId)
        {
            if (!_broken) return inner.Get(jobId);
            _broken = false;
            throw new InvalidOperationException("测试：读取出错");
        }
        public Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick)
        {
            (_broken, BreakAfterClaim) = (BreakAfterClaim, false);
            return inner.TryClaimAsync(jobId, expectedVersion, rmsId, nowTick);
        }
        public Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null) =>
            LoseWrite?.Invoke(to) == true ? Task.FromResult(false) : inner.TransitionAsync(jobId, claimVersion, from, to, nowTick, mutate);
        public Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason) => inner.ReleaseToPoolAsync(jobId, claimVersion, nowTick, reason);
        public Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick) => inner.CompleteAsync(jobId, claimVersion, nowTick);
        public IReadOnlyDictionary<string, int> PortRemaining() => inner.PortRemaining();
        public Task AppendOutboxAsync(OutboxEvent e) => inner.AppendOutboxAsync(e);
        public Task ChargeStartedAsync(JobRecord job, double? soc) { log.Add($"开始 {job.JobId} 车{job.ClaimedBy} {job.ChargerCode} {soc}"); return Task.CompletedTask; }
        public Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => inner.AddEvasionStatsAsync(day, rows);
        public Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => inner.SetEvasionAdviceAsync(day, rows);
        public Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since) => inner.LoadEvasionStatsAsync(since);
        public Task ChargeEndedAsync(string jobId, double? soc) { log.Add($"结束 {jobId} {soc}"); return Task.CompletedTask; }
    }

    /// <summary>会出错的内核存储：Broken = 车辆行写不进；LateCommit = 下一次提交路线报超时，之后 ApplyLate 才真正写成</summary>
    public class FlakyStore : System.Reflection.DispatchProxy
    {
        private readonly InMemoryKernelStore _inner = new();
        private RouteCommitGroup? _late;
        public volatile bool Broken, LateCommit;
        public static FlakyStore Create(out IKernelStore port) => (FlakyStore)(object)(port = Create<IKernelStore, FlakyStore>());
        public void ApplyLate() => _inner.CommitRouteGroupAsync(_late!);
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
        {
            if (Broken && m!.Name == nameof(IKernelStore.SaveVehicleAsync)) return Task.FromException(new TimeoutException("测试：库写不进"));
            if (LateCommit && m!.Name == nameof(IKernelStore.CommitRouteGroupAsync)) { LateCommit = false; _late = (RouteCommitGroup)args![0]!; return Task.FromException(new TimeoutException("测试：写库超时")); }
            return m!.Invoke(_inner, args);
        }
    }

    private sealed class FakeVehicles : IVehicleCommandPort, IVehicleEventPort
    {
        public Dictionary<int, Route> Routes { get; } = [];
        private long _seq;
        private readonly Dictionary<int, string> _route = [];
        public Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct = default) { _route[rmsId] = route.RouteId; Routes[rmsId] = route; return Task.CompletedTask; }
        /// <summary>车还在起点：取消后回报停在第 0 步</summary>
        public Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct = default)
        {
            TaskProgress?.Invoke(new(rmsId, _route[rmsId], KernelTaskStatus.Cancelled, StopStep: 0));
            return Task.CompletedTask;
        }
        public Task InvalidateCommandsAsync(int rmsId, string requestId, CancellationToken ct = default) => Task.CompletedTask;
        public void Accept(int id, string route) => TaskProgress?.Invoke(new(id, route, KernelTaskStatus.Accepted));
        public void Finish(int id, string route) => TaskProgress?.Invoke(new(id, route, KernelTaskStatus.Completed, Routes[id].LastStep));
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
