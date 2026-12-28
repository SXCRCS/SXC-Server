using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
using Kean.Infrastructure.Connection.Kernel.FourWay;

/// <summary>真实内核 + 派车执行器 + 内存作业库：上限从快照、派车、提交整条链路都生效。1、2 号车在第 1 层，3 号车停在第 2 层维护。</summary>
static partial class KernelTests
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

    /// <summary>提升机都停用、单子在别的层：不派车，不能派出去才发现没有路、再放回；启用后自动派</summary>
    public static async Task LiftDisabledAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync(cap: null);
        var lifts = s.Builder.Map.Facilities!.Where(f => f.Kind == ResourceKind.Lift).Select(f => Resource.Lift(f.Id)).ToList();
        foreach (var lift in lifts) await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(lift, "测试"));
        await s.AddJobAsync("A");
        var until = DateTime.UtcNow.AddSeconds(4);
        await s.TickAsync(() => DateTime.UtcNow > until);
        var j = s.Store.Get("A")!;
        int back = s.Coordinator.AlarmsSnapshot().Count(a => a.Contains("放回待派"));
        bool kept = j is { Status: JobStatus.New, ClaimVersion: 0 } && back == 0;
        string at = $"{j.Status}，派过 {j.ClaimVersion} 次，放回 {back} 次";
        foreach (var lift in lifts) await s.Runtime.ManualAsync(new ManualCommand.ReleaseResourceQuarantine(lift));
        if (kept) await s.TickAsync(() => s.Store.Get("A")!.Status == JobStatus.Dispatched);
        check(kept, $"{lifts.Count} 台提升机都停用、单子在别的层：不派出去（{at}），启用后自动派");
    }

    /// <summary>认领以后没走完提交（写库失败、提交前出错），不能把车和单锁死；充电位全被占时，电量够的车照常派</summary>
    public static async Task SubmitAsync(Action<bool, string> check)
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
        // 第 2 层没有能干活的车：缺车连续满防抖时间才从第 1 层叫；中途不缺了，重新计
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, debounce: 3);
            await s.AddJobAsync("A");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await s.TickAsync(() => watch.ElapsedMilliseconds > 1600);
            await s.Coordinator.CancelJobAsync("A", (await s.Runtime.QueryAsync()).NowTick, false, "测试");
            await s.TickAsync(() => watch.ElapsedMilliseconds > 1800);
            await s.AddJobAsync("B");
            watch.Restart();
            await s.TickAsync(() => s.Store.Get("B")!.Status == JobStatus.Dispatched);
            check(s.Store.Get("A")!.Status == JobStatus.Cancelled && s.Store.Get("B")!.ClaimedBy is 1 or 2 && watch.ElapsedMilliseconds >= 2900, $"防抖：缺车连续满 3 秒才从别的层叫车，中途单没了就重新计（用了 {watch.ElapsedMilliseconds} 毫秒）");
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
        // A 的路线没了要收尾，但它的指令记录每次都读不出来；B 不受影响
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null);
            await s.AddJobAsync("A");
            await s.TickAsync(() => s.Store.Get("A")!.Status == JobStatus.Dispatched);
            s.Unreadable.Add("A");
            await s.Runtime.ManualAsync(new ManualCommand.CancelRoute(s.Store.Get("A")!.ClaimedBy!.Value));
            foreach (var id in new[] { "B", "C", "D" }) await s.AddJobAsync(id);   // 四张单一台车排不下，要再叫一台
            await s.TickAsync(() => s.Store.Get("B")!.Status == JobStatus.Dispatched, ignoreErrors: true);
            check(s.Store.Get("A") is { Status: JobStatus.Dispatched, ClaimedBy: not null }, "真实内核：一张单对账一直出错，别的单照常派；出错的单保持原样");
            await Task.Delay(300);
            await s.TickAsync(() => true);
            check(s.Coordinator.AlarmsSnapshot().Count(a => a.Contains("A 处理出错")) == 1, "真实内核：对账一直出错的单只记一次日志，不刷屏");
            s.Unreadable.Clear();
            await s.TickAsync(() => s.Store.Get("A")!.ClaimVersion == 2);
            check(true, "真实内核：读得出来以后，出错的单自动收回重派");
        },
        // 移位转了待人工、车已空闲，解绑写不进库
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null);
            await s.ManualMoveAsync();
            await s.AddJobAsync("B");
            await s.TickAsync(() => { s.Vehicles.Idle(2, World.Cell(1, 140)); return s.Store.Get("B")!.Status == JobStatus.Dispatched; }, ignoreErrors: true);
            check(s.Store.Get("MOVE") is { Status: JobStatus.ManualRequired }, "真实内核：一张待人工的移位解绑时一直出错，别的单照常派");
        },
        .. FaultAlarmCases(check),
        .. ChargingCases(check),
        ];
        await Task.WhenAll(cases.Select(async run => { try { await run(); } catch (Exception ex) { lock (failed) failed.Add(ex.Message); } }));
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed));
    }

    /// <summary>一张单连续处理出错满 1 分钟才报警，写清哪一步、什么原因；时间用固定时钟拨</summary>
    public static Func<Task>[] FaultAlarmCases(Action<bool, string> check) =>
    [
        // A 的路线没了要收尾，但指令记录读不出来
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null);
            var t0 = DateTime.UtcNow;
            s.Now = t0;
            async Task FailAsync()
            {
                s.Unreadable.Add("A");
                await s.Runtime.ManualAsync(new ManualCommand.CancelRoute(s.Store.Get("A")!.ClaimedBy!.Value));
                int n = s.Reads;
                await s.TickAsync(() => s.Reads > n + 2);
            }
            async Task PassAsync(double seconds) { s.Now = s.Now!.Value.AddSeconds(seconds); int n = s.Reads; await s.TickAsync(() => s.Reads > n + 2); }
            await s.AddJobAsync("A");
            await s.TickAsync(() => s.Store.Get("A")!.Status == JobStatus.Dispatched);
            int car = s.Store.Get("A")!.ClaimedBy!.Value;
            await FailAsync();
            await PassAsync(59);
            check(s.ManualChecks.Count == 0, "出错报警：连续出错 59 秒还不报");
            await PassAsync(1);
            check(s.ManualChecks.Count == 1, "出错报警：满 1 分钟报一次");
            var (rms, text) = s.ManualChecks[0];
            check(rms == car && text.Contains($"作业 A（车 {car}）") && text.Contains("核对行走请求") && text.Contains(t0.ToLocalTime().ToString("MM-dd HH:mm:ss")) && text.EndsWith("测试：指令记录读不出来"),
                "出错报警：写清哪张单、哪台车、哪一步、从什么时候开始、错误原文：" + text);
            await PassAsync(50); await PassAsync(50);
            check(s.ManualChecks.Count == 1, "出错报警：原因没变，不重复报");
            s.Reason = "测试：连不上数据库";
            await PassAsync(1);
            check(s.ManualChecks.Count == 2 && s.ManualChecks[1].Text.EndsWith("测试：连不上数据库"), "出错报警：原因变了，再报一次新的原因");
            s.Reason = "测试：指令记录读不出来";
            await PassAsync(61);
            check(s.ManualChecks.Count == 2, "出错报警：又变回报过的原因，不再报");
            for (int i = 0; i < 12; i++) { s.Reason = $"测试：第 {i} 种原因"; await PassAsync(10); }
            check(s.ManualChecks.Count is 4 or 5, $"出错报警：原因一直在变，一张单一分钟最多报一条（2 分钟报了 {s.ManualChecks.Count - 2} 条）");
            s.Unreadable.Clear(); s.Reason = "测试：指令记录读不出来";
            await s.TickAsync(() => s.Store.Get("A") is { ClaimVersion: 2, Status: JobStatus.Dispatched });
            s.ManualChecks.Clear();
            await FailAsync();
            await PassAsync(30);
            check(s.ManualChecks.Count == 0, "出错报警：恢复过，再出错重新计时");
            await PassAsync(30);
            check(s.ManualChecks.Count == 1, "出错报警：恢复后又连续出错 1 分钟，能再报");
        },
        // 瞬时出错、下一拍就好；很久以后又出一次错
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null);
            s.Now = DateTime.UtcNow;
            await s.ManualMoveAsync();
            const int car = 2;
            async Task PassAsync(double seconds) { s.Now = s.Now!.Value.AddSeconds(seconds); int n = s.Reads; await s.TickAsync(() => { s.Vehicles.Idle(car, World.Cell(1, 140)); return s.Reads > n + 2; }); }
            await PassAsync(0);
            // 车转维护，解绑这一步 5 分钟没再做；没做的时间不算连续出错
            await s.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(car, "检修", "测试"));
            int ticks = 0;
            await s.TickAsync(() => ticks++ > 5);
            s.Now = s.Now!.Value.AddSeconds(300);
            await s.TickAsync(() => ticks++ > 15);
            await s.Runtime.ManualAsync(new ManualCommand.ExitMaintenance(car, "测试"));
            s.Vehicles.Report(car, 1, World.Cell(1, 140));
            await PassAsync(0); await PassAsync(30);
            check(s.ManualChecks.Count == 0, "出错报警：隔了很久又出一次错，不算连续，不报");
        },
        // 待人工的移位：对账每拍都成功，解绑每拍都出错
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null);
            s.Now = DateTime.UtcNow;
            await s.ManualMoveAsync();
            async Task PassAsync(double seconds) { s.Now = s.Now!.Value.AddSeconds(seconds); int n = s.Reads; await s.TickAsync(() => { s.Vehicles.Idle(2, World.Cell(1, 140)); return s.Reads > n + 2; }); }
            await PassAsync(0); await PassAsync(30); await PassAsync(29);
            check(s.ManualChecks.Count == 0, "出错报警：待人工的移位解绑出错 59 秒还不报");
            await PassAsync(1); await PassAsync(90);
            check(s.ManualChecks.Count == 1 && s.ManualChecks[0].Text.Contains("解绑"), "出错报警：对账一直成功、解绑一直出错，照样满 1 分钟报一次");
            s.Jobs.BreakRelease = null;
            await s.TickAsync(() => { s.Vehicles.Idle(2, World.Cell(1, 140)); return s.Store.Get("MOVE")!.Status == JobStatus.Cancelled; });
            check(s.ManualChecks.Count == 1, "出错报警：写得进库以后自动解绑、移位作废，不再报");
        },
    ];

    /// <summary>充电、调车里一台车出错，不拖住别的车；重启后换桩照样按实际充了多久算</summary>
    public static Func<Task>[] ChargingCases(Action<bool, string> check) =>
    [
        // 两台车都低电量、各有空桩；1 号车的充电作业每次都建不成
        async () =>
        {
            ChargerConfig[] two = [new("C1", 1, World.Cell(1, 110)), new("C2", 1, World.Cell(1, 60))];
            await using var s = await Site.CreateAsync(cap: null, chargers: two, charging: new ChargingConfig(Enabled: true, EvalPeriodSeconds: 0.05, MaxQueueLength: 0));
            s.Now = DateTime.UtcNow;
            s.Telemetry.Report(2, 25, DateTime.UtcNow, 2);
            int tries = 0;
            s.Jobs.BreakAdd = id => id.StartsWith("CHG-1-") && ++tries > 0;
            bool Go(int rms) => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.ClaimedBy == rms && j.Status == JobStatus.Dispatched);
            await s.TickAsync(() => { s.Now = s.Now!.Value.AddSeconds(1); return Go(2); }, ignoreErrors: true);
            check(!Go(1), "真实内核：1 号车去充电一直出错，2 号车照常去充电");
            await s.TickAsync(() => { s.Now = s.Now!.Value.AddSeconds(1); return s.ManualChecks.Count > 0; }, ignoreErrors: true);
            check(s.ManualChecks is [(1, var text)] && text.StartsWith("车 1 ") && text.Contains("去充电") && text.EndsWith("测试：作业写不进库"), "真实内核：一台车的充电连续出错满 1 分钟报警，写清哪台车、哪一步、什么原因：" + s.ManualChecks[0].Text);
            s.Jobs.BreakAdd = null;
            await s.TickAsync(() => { s.Now = s.Now!.Value.AddSeconds(1); return Go(1); }, ignoreErrors: true);
            check(true, "真实内核：库好了，1 号车自动去充电");
        },
        // 认领没写进库，接着作废也没写进去：以后补作废，不留没人管的作业
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 110)), charging: new ChargingConfig(Enabled: true, EvalPeriodSeconds: 0.05, MaxQueueLength: 0));
            int lost = 0;
            s.Jobs.LoseClaim = true;
            s.Jobs.LoseWrite = to => to == JobStatus.Cancelled && lost++ == 0;
            await s.TickAsync(() => s.Store.All().Any(j => j is { Kind: IntentKind.Charging, Status: JobStatus.Dispatched }));
            await s.TickAsync(() => s.Store.All().All(j => j.Status != JobStatus.New));
            check(lost > 0 && s.Store.All().Count(j => j.Status == JobStatus.Cancelled) == 1, "真实内核：充电作业认领和作废都没写进库，下一拍补作废，不留没人管的作业");
        },
        // 第 2、3 层都缺车；去第 2 层的调车作业每次都建不成（先挑的是 1 号车），另一台照样调走
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, auto: true);
            foreach (int layer in new[] { 2, 3 })
                await s.Store.AddAsync(new JobRecord { JobId = "W" + layer, Kind = IntentKind.Transport, Pickup = new PoseGoal(layer, World.Cell(layer, 60)), Dropoff = new PoseGoal(layer, World.Cell(layer, 80)), OrderTimeUtc = DateTime.UtcNow, PreconditionsMet = false });
            int? broken = null;
            s.Jobs.BreakAdd = id => id.StartsWith("LYR-") && int.Parse(id.Split('-')[1]) is var r && r == (broken ??= r);
            await s.TickAsync(() => s.Store.All().Any(j => j.JobId.StartsWith("LYR-") && j.Status == JobStatus.Dispatched), ignoreErrors: true);
            check(s.Store.All().Single(j => j.JobId.StartsWith("LYR-")).ClaimedBy != broken, "真实内核：一台车的调车出错，另一台照常调走");
        },
        // 重启前 2 号车已经在唯一的桩上充了 11 分钟、电量 65%；1 号车 25%，该换桩了
        async () =>
        {
            foreach (var (minutes, swap) in new[] { (11, true), (5, false) })
            {
                await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 140)), charging: new ChargingConfig(Enabled: true, EvalPeriodSeconds: 0.05, MaxQueueLength: 0));
                s.Telemetry.Report(2, 65, DateTime.UtcNow, 2);
                var at = new PoseGoal(1, World.Cell(1, 140));
                s.Store.Restore(JobRecord.Rehydrate(new JobRecord { JobId = "CHG-2-0-1", Kind = IntentKind.Charging, Pickup = at, Dropoff = at, ChargerCode = "C1", OrderTimeUtc = DateTime.UtcNow.AddMinutes(-minutes) },
                    JobStatus.InService, 4, 1, 1, 2, "s:CHG-2-0-1:S1:C1", (await s.Runtime.QueryAsync()).NowTick - minutes * 600, null, null, null));
                var until = DateTime.UtcNow.AddSeconds(1.5);
                bool Swapping() => s.Coordinator.AlarmsSnapshot().Any(a => a.Contains("桩 C1 让给电量 25% 的车1"));
                await s.TickAsync(() => DateTime.UtcNow > until || Swapping());
                check(Swapping() == swap, $"真实内核：后端重启前已经充了 {minutes} 分钟的车，低电量的车来了{(swap ? "马上换桩，不从重启那一刻重新等 10 分钟" : "还不换")}");
            }
        },
        // 桩上的车该让，但第 1 层没有能停的点：低电量的车不在原地干等，去第 2 层充
        async () =>
        {
            ChargerConfig[] two = [new("C1", 1, World.Cell(1, 140)), new("C2", 2, World.Cell(2, 60))];
            await using var s = await Site.CreateAsync(cap: null, chargers: two, charging: new ChargingConfig(Enabled: true, EvalPeriodSeconds: 0.05, MaxQueueLength: 0));
            s.Telemetry.Report(1, 15, DateTime.UtcNow, 2);
            s.Telemetry.Report(2, 50, DateTime.UtcNow, 2);
            var at = new PoseGoal(1, World.Cell(1, 140));
            s.Store.Restore(JobRecord.Rehydrate(new JobRecord { JobId = "CHG-2-0-1", Kind = IntentKind.Charging, Pickup = at, Dropoff = at, ChargerCode = "C1", OrderTimeUtc = DateTime.UtcNow },
                JobStatus.InService, 4, 1, 1, 2, "s:CHG-2-0-1:S1:C1", 0, null, null, null));
            await s.TickAsync(() => s.Store.All().Any(j => j is { Kind: IntentKind.Charging, ClaimedBy: 1, ChargerCode: "C2" }));
            check(s.Store.Get("CHG-2-0-1")!.Status == JobStatus.InService, "真实内核：要换桩但桩上的车没有地方停：低电量的车去别的层充，桩上的车接着充");
        },
        // 2 号车在桩上充到 65%，来了新单：叫走，充电记录写上结束时间和电量；记录写不进库不影响派车
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 140)), charging: Fast);
            s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
            await s.ChargingAsync(2, 65);
            s.Jobs.BreakRecord = true;
            await s.AddJobAsync("A"); await s.AddJobAsync("B"); await s.AddJobAsync("C"); await s.AddJobAsync("D");   // 四张单一台车排不下，要叫两台
            await s.TickAsync(() => s.Store.Get("CHG-2-0-1")!.Status == JobStatus.Cancelled);
            await s.TickAsync(() => s.Store.All().Any(j => j is { Kind: IntentKind.Transport, ClaimedBy: 2, Status: JobStatus.Dispatched }));
            check(s.Charges.Count(x => x == "打断 CHG-2-0-1 65") == 1 && s.Charges.Count == 1 && s.Coordinator.AlarmsSnapshot().Any(a => a.Contains("充电记录没写上")),
                "真实内核：充电中被新单叫走，写上充电结束、算被打断；记录写不进库只记日志，车照样去干活：" + string.Join("，", s.Charges));
        },
        // 充电中的作业被取消
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 140)), charging: Fast);
            s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
            await s.ChargingAsync(2, 50);
            await s.Coordinator.CancelJobAsync("CHG-2-0-1", 0, false, "测试");
            await s.TickAsync(() => s.Store.Get("CHG-2-0-1")!.Status == JobStatus.Cancelled);
            check(s.Charges.Count(x => x == "打断 CHG-2-0-1 50") == 1, "真实内核：充电中的作业被取消，也写上充电结束，只写一次：" + string.Join("，", s.Charges));
        },
        // 充满 2 次就强制的配置：充到 100% 清零，充到 95% 才计次；只强制一次
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 140)), charging: Fast with { ForceFullEvery = 2 });
            s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
            int n = 10;
            async Task<bool> ForcedAsync(double upTo)   // 从 25% 充到 upTo，返回这一次是不是强制充满
            {
                s.Telemetry.Report(2, 25, DateTime.UtcNow, ++n);
                JobRecord? j = null;
                await s.TickAsync(() => (j = s.Store.All().SingleOrDefault(x => x is { Kind: IntentKind.Charging, ClaimedBy: 2, Status: JobStatus.InService })) is not null);
                s.Telemetry.Report(2, upTo, DateTime.UtcNow, ++n);
                await s.TickAsync(() => s.Store.Get(j!.JobId)!.Status == JobStatus.Completed);
                return JobRules.IsFullChargeJob(j!.JobId);
            }
            var full = new List<bool>();
            foreach (int upTo in new[] { 95, 100, 95, 95, 100, 95 }) full.Add(await ForcedAsync(upTo));
            check(full.SequenceEqual([false, false, false, false, true, false]), "真实内核：充到 100% 次数就清零；攒够 2 次强制充满一次，充满后恢复平常规则：" + string.Join(" ", full));
        },
        // 电量低于关机保护线：进报警记录，没充上来以前只报一次
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 110)), charging: Fast);
            s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
            int n = 10;
            async Task SocAsync(double soc) { s.Telemetry.Report(2, soc, DateTime.UtcNow, ++n); var until = DateTime.UtcNow.AddMilliseconds(300); await s.TickAsync(() => DateTime.UtcNow > until); }
            foreach (double soc in new[] { 4d, 3, 5, 4 }) await SocAsync(soc);
            check(s.ManualChecks is [(2, var text)] && text.Contains("4%") && text.Contains("关机保护线"), "真实内核：电量低于关机保护线进报警记录，来回跳也只报一次：" + string.Join("；", s.ManualChecks.Select(x => x.Text)));
            await SocAsync(80);
            await SocAsync(4);
            check(s.ManualChecks.Count == 2, "真实内核：充上来以后又低了，再报一次");
        },
        // 唯一的充电位停用了：25% 的车上一直写着原因，启用后自己消失并去充电
        async () =>
        {
            var c1 = new ChargerConfig("C1", 1, World.Cell(1, 110));
            await using var s = await Site.CreateAsync(cap: null, charger: c1, charging: Fast with { CooldownTicks = 60 });
            await s.DisableAsync(c1);
            string? Hint() => s.Coordinator.CarWaitsSnapshot().GetValueOrDefault(1)?.Code;
            await s.TickAsync(() => Hint() == TaskWait.ChargeNone);
            bool kept = true;
            var until = DateTime.UtcNow.AddSeconds(1);
            await s.TickAsync(() => { kept &= Hint() == TaskWait.ChargeNone; return DateTime.UtcNow > until; });
            check(kept && s.Coordinator.CarWaitsSnapshot().Count == 1 && s.ManualChecks.Count == 0 && s.Coordinator.AlarmsSnapshot().Count(a => a.Contains("车1 Unreachable")) == 1,
                "真实内核：没有能去的充电位，车上一直写着原因；日志 60 拍一条，不报警");
            s.Coordinator.DispatchPaused = true;
            await s.TickAsync(() => Hint() is null);
            check(true, "真实内核：暂停派车时本来就不去充电，车上不提示");
            s.Coordinator.DispatchPaused = false;
            await s.TickAsync(() => Hint() == TaskWait.ChargeNone);
            await s.Runtime.ManualAsync(new ManualCommand.ReleaseResourceQuarantine(Resource.ChargingPoint(c1.CellIdx)));
            await s.TickAsync(() => Hint() is null && s.Store.All().Any(j => j is { Kind: IntentKind.Charging, ClaimedBy: 1, Status: JobStatus.Dispatched }));
            check(true, "真实内核：充电位启用后，车去充电，提示消失");
        },
        // 停在桩上、系统按充电中算，车却没报在充电
        async () =>
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 140)), charging: Fast);
            s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
            s.Telemetry.Report(2, 50, DateTime.UtcNow, 2, false);   // 到桩以前报的
            await s.ChargingAsync(2);
            TaskWait? Hint() => s.Coordinator.CarWaitsSnapshot().GetValueOrDefault(2);
            bool early = false;
            var until = DateTime.UtcNow.AddSeconds(1);
            await s.TickAsync(() => { early |= Hint() is not null; return DateTime.UtcNow > until; });
            check(!early, "真实内核：刚到桩，车还没报过新状态，不提示");
            s.Telemetry.Report(2, 50, DateTime.UtcNow, 3, false);
            await s.TickAsync(() => Hint() is { Code: TaskWait.NotCharging } w && w.Cell == World.Cell(1, 140));
            check(s.ManualChecks.Count == 0 && s.Coordinator.AlarmsSnapshot().Count(a => a.Contains("没报在充电")) == 1, "真实内核：到桩以后车报了状态、却不是充电中，当场在车上提示，日志记一条，不报警");
            s.Telemetry.Report(2, 51, DateTime.UtcNow, 4, true);
            await s.TickAsync(() => Hint() is null);
            check(true, "真实内核：车报了充电中，提示消失");
            s.Telemetry.Report(2, 51, DateTime.UtcNow, 5);
            for (int i = 0; i < 10; i++) { await s.Coordinator.TickAsync((await s.Runtime.QueryAsync()).NowTick); await Task.Delay(20); }
            check(Hint() is null, "真实内核：车型不报充电状态的，不提示");
        },
    ];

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
            var lost = await rt.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, "R1", 1), 1, 3, jobId: "J", requestId: "R1", claimVersion: 1);
            bool sentEarly = io.Routes.ContainsKey(1);
            for (int i = 0; i < 5; i++) { await Task.Delay(100); await rt.PumpAsync(); }
            store.ApplyLate();
            var again = await GoAsync(rt, io, 3, "R1");
            Check(lost.Outcome == CommitOutcome.InProgress && !sentEarly && again.Accepted && io.Routes.ContainsKey(1) && store.Inner.Vehicles[1].Route?.RouteId == io.Routes[1].RouteId,
                $"真实内核：新路线写库超时：没写成前不发给车，回“还在写”；迟到才写进去的旧内容不盖掉新的，重写成了就发（{lost.Outcome}，{again.Message}）");
        }
        // 1 号车要去的格先被 2 号车占着，排队；2 号车让开了，这几秒库正好取不到路线号
        {
            var (rt, io, store) = await StartAsync();
            await using var _ = rt;
            await rt.RegisterVehicleAsync(2, "m", new Pose(1, 5, TravelAxis.Main));
            io.Report(2, 1, 5);
            async Task PumpAsync(int times) { for (int i = 0; i < times; i++) { await rt.PumpAsync(); await Task.Delay(100); } }
            store.RouteIds = 1;
            var queued = await rt.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, "R1", 1), 1, 5, jobId: "J", requestId: "R1", claimVersion: 1);
            store.RouteIds = 1;
            var away = await rt.SubmitMoveAsync(MoveAdmission.Manual, 2, 10, requestId: "M");
            io.Accept(2, away.RouteId!);
            for (int c = 6; c <= 10; c++) { await PumpAsync(1); io.Report(2, 1, c); }
            io.Finish(2, away.RouteId!);
            await rt.TakeJamsAsync();   // 2 号车还没走时报的不算
            await PumpAsync(20);
            var jams = await rt.TakeJamsAsync();
            store.RouteIds = int.MaxValue;
            await PumpAsync(10);
            var car = (await rt.QueryAsync()).Vehicles.Single(v => v.RmsId == 1);
            Check(queued.Queued && away.Accepted && jams.Count == 0 && car.RouteId is not null, $"真实内核：排队时库短暂出错，不算没有路，库好了接着走（报堵 {jams.Count} 次，路线 {car.RouteId}，排队 {car.PendingGoal}）");
        }
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed));
    }

    /// <summary>排队的行走请求：场上能走了就一定要再算一次，不能因为那一刻正好试过、库出错、别的车出错就漏掉</summary>
    public static async Task RetryAsync(Action<bool, string> check)
    {
        var map = new SiteMap(20, 1, Enumerable.Range(0, 20).Select(i => new CellMeta(i, i, 0, CellType.Road)).ToArray(), Layers: [1]) { TickMs = 100 };
        var failed = new List<string>();
        void Check(bool ok, string what) { try { check(ok, what); } catch (Exception ex) { failed.Add(ex.Message); } }

        // 两台车各在一头，脚边那格被人工隔离，都在排队；按时重试的次数用完了，之后只有场地变了才再算
        async Task<(SiteRuntime Rt, FlakyStore Store, StepClock Clock)> StuckAsync()
        {
            var (io, clock) = (new FakeVehicles(), new StepClock());
            var store = FlakyStore.Create(out var port);
            var rt = new SiteRuntime(map, [new FourWayModelAdapter("m")], io, io, clock, port);
            foreach (var (id, at, shut, goal) in new[] { (1, 0, 1, 5), (2, 19, 18, 15) })
            {
                await rt.RegisterVehicleAsync(id, "m", new Pose(1, at, TravelAxis.Main));
                io.Report(id, 1, at);
                await rt.ManualAsync(new ManualCommand.QuarantineCell(shut, "测试"));
                var r = await rt.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, "R" + id, 1), id, goal, jobId: "J" + id, requestId: "R" + id, claimVersion: 1);
                if (!r.Queued) throw new InvalidOperationException($"没有排队：{r.Message}");
            }
            await PumpAsync(rt, clock, 30);
            return (rt, store, clock);
        }
        static async Task PumpAsync(SiteRuntime rt, StepClock clock, int ticks) { for (int i = 0; i < ticks; i++) { clock.Step(100); try { await rt.PumpAsync(); } catch (TimeoutException) { } } }   // 出错同正式宿主：下一拍照常
        static async Task<VehicleView> CarAsync(SiteRuntime rt, int id) => (await rt.QueryAsync()).Vehicles.Single(v => v.RmsId == id);

        // 新路线还没写进库、没发给车，库刚好、还没重写，这时来了取消或别的单：那次写库把路线一起写进去了，路线照样要发，取消才收得了尾
        foreach (bool slow in new[] { false, true })   // slow = 写库过一会儿才有结果，同真库
            foreach (bool cancel in new[] { true, false })
            {
                var (io, clock) = (new FakeVehicles(), new StepClock());
                var store = FlakyStore.Create(out var port);
                await using var rt = new SiteRuntime(map, [new FourWayModelAdapter("m")], io, io, clock, port);
                await rt.RegisterVehicleAsync(1, "m", new Pose(1, 0, TravelAxis.Main));
                io.Report(1, 1, 0);
                await rt.QueryAsync();
                Task<MoveResult> Go(string id, int goal) => rt.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, id, 1), 1, goal, jobId: "J" + id, requestId: id, claimVersion: 1);
                store.NoCommit = true;
                await Go("R1", 5);
                bool early = io.Routes.ContainsKey(1);
                store.NoCommit = false;
                store.Fault = slow ? (m, _) => m == nameof(IKernelStore.SaveVehicleAsync) ? Task.Delay(5) : null : null;
                clock.Step(5000);   // 该重写了，还没有别的消息
                if (cancel) await rt.CancelRequestAsync("R1"); else await Go("R2", 8);
                if (io.Routes.TryGetValue(1, out var sent) && !cancel) io.Accept(1, sent.RouteId);
                for (int i = 0; i < 10; i++) { await Task.Delay(10); await PumpAsync(rt, clock, 1); }
                var car = await CarAsync(rt, 1);
                Check(!early && io.Routes.ContainsKey(1) && (!cancel || car is { State: VehicleState.Idle, RouteId: null, CancelPending: false }),
                    $"真实内核：路线没写进库时来了{(cancel ? "取消" : "新单")}（写库{(slow ? "要等一会儿" : "当场写完")}）：路线照样发给车，{(cancel ? "取消收得了尾" : "不会一直不发")}（发了 {io.Routes.ContainsKey(1)}，{car.State}，取消中 {car.CancelPending}）");
            }

        {
            var (rt, _, clock) = await StuckAsync();
            await using var _ = rt;
            clock.Step(100);
            await rt.ManualAsync(new ManualCommand.QuarantineCell(10, "测试"));   // 不相干的变化，让它这一拍先试一次
            await rt.PumpAsync();
            await rt.ManualAsync(new ManualCommand.ReleaseQuarantine(1));
            await rt.PumpAsync();                    // 定时拍有快有慢，同一拍里会跑两次
            await PumpAsync(rt, clock, 10);
            Check((await CarAsync(rt, 1)).RoutePurpose == RoutePurpose.BusinessMove, "真实内核：刚试过、同一拍里路通了，接着算，直接去终点，不靠让路绕一下");
        }
        {
            var (rt, store, clock) = await StuckAsync();
            await using var _ = rt;
            store.RouteIds = 0;
            await rt.ManualAsync(new ManualCommand.ReleaseQuarantine(1));
            await PumpAsync(rt, clock, 1);
            store.RouteIds = int.MaxValue;
            await PumpAsync(rt, clock, 10);
            Check((await CarAsync(rt, 1)).RouteId is not null, "真实内核：路通了那一刻库正好出错，库好了接着算，不会一直停着");
        }
        {
            var (rt, store, clock) = await StuckAsync();
            await using var _ = rt;
            store.BrokenCar = 1;
            await rt.ManualAsync(new ManualCommand.QuarantineCell(5, "测试"));   // 1 号车走不了的原因变了，要写库，正好写不进
            await rt.ManualAsync(new ManualCommand.ReleaseQuarantine(18));
            await PumpAsync(rt, clock, 10);
            Check((await CarAsync(rt, 2)).RouteId is not null, "真实内核：1 号车写库出错，同时 2 号车的路通了，2 号车照常出发");
        }
        // 前车路上连着改目的地，最后一个还在排队时断线；回来以后和后车互相等，也要认出来
        {
            var (io, clock) = (new FakeVehicles(), new StepClock());
            var road = new SiteMap(60, 1, Enumerable.Range(0, 60).Select(i => new CellMeta(i, i, 0, CellType.Road)).ToArray(), Layers: [1], Config: new KernelConfig(OfflineMaintenanceTicks: 0)) { TickMs = 100 };
            await using var rt = new SiteRuntime(road, [new FourWayModelAdapter("m")], io, io, clock, new InMemoryKernelStore());
            foreach (var (id, at, goal) in new[] { (1, 3, 59), (2, 0, 55) })
            {
                await rt.RegisterVehicleAsync(id, "m", new Pose(1, at, TravelAxis.Main));
                io.Report(id, 1, at);
                var r = await rt.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, "R" + id, 1), id, goal, jobId: "J" + id, requestId: "R" + id, claimVersion: 1);
                io.Accept(id, r.RouteId!);
            }
            await PumpAsync(rt, clock, 1);
            bool queued = false;
            for (int c = 4, n = 0; c < 40 && !queued; c++)
            {
                io.Report(1, 1, c);
                await PumpAsync(rt, clock, 1);
                var r = await rt.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, "X" + n, 1), 1, 58 - n % 2, jobId: "J1", requestId: "X" + n++, claimVersion: 1);
                if (r.RouteId is { } route) io.Accept(1, route);
                await rt.PumpAsync();
                queued = r.Queued;
            }
            io.Connect(1, false);
            await PumpAsync(rt, clock, 600);
            io.Connect(1, true);
            var v = await CarAsync(rt, 1);
            int end = v.OccupiedCells.Max();
            for (int c = v.LastConfirmed.CellIdx; c <= end; c++) io.Report(1, 1, c);
            await PumpAsync(rt, clock, 40);
            for (int c = 1; c < end - 1; c++) io.Report(2, 1, c);
            string? last = null;
            for (int i = 0; i < 60; i++) { await PumpAsync(rt, clock, 1); if (io.Routes[1].RouteId != last) io.Accept(1, last = io.Routes[1].RouteId); }
            v = await CarAsync(rt, 1);
            Check(queued && (v.GrantedStep > v.ConfirmedStep || v.LastConfirmed.CellIdx > end), $"真实内核：断线回来时还排着另一个目的地（{queued}），和后车互相等也能接着走（停在 {v.LastConfirmed.CellIdx}/{end}，路线 {v.RouteId}，放行到第 {v.GrantedStep} 步，排队去 {v.PendingGoal}）");
        }
        // 前车断线很久才回来，剩下的路要重算；后车排在它后面、计划要经过的格早过了点。前车等后车的预约，后车等前车让开
        {
            var (io, clock) = (new FakeVehicles(), new StepClock());
            await using var rt = new SiteRuntime(map with { Config = new KernelConfig(OfflineMaintenanceTicks: 0) }, [new FourWayModelAdapter("m")], io, io, clock, new InMemoryKernelStore());
            foreach (var (id, at, goal) in new[] { (1, 3, 19), (2, 0, 15) })
            {
                await rt.RegisterVehicleAsync(id, "m", new Pose(1, at, TravelAxis.Main));
                io.Report(id, 1, at);
                var r = await rt.SubmitMoveAsync(new MoveAdmission(MoveAuthority.Business, "R" + id, 1), id, goal, jobId: "J" + id, requestId: "R" + id, claimVersion: 1);
                io.Accept(id, r.RouteId!);
            }
            await PumpAsync(rt, clock, 1);
            string first = (await CarAsync(rt, 1)).RouteId!;
            io.Connect(1, false);
            await PumpAsync(rt, clock, 600);
            io.Connect(1, true);
            io.Report(1, 1, 3);
            int end = io.Routes[1].Poses[(await CarAsync(rt, 1)).GrantedStep].CellIdx;
            for (int c = 4; c <= end; c++) io.Report(1, 1, c);   // 走完断线前已放行的
            await PumpAsync(rt, clock, 40);
            for (int c = 1; c < end - 1; c++) io.Report(2, 1, c);   // 后车跟到它身后
            for (int i = 0; i < 40; i++) { await PumpAsync(rt, clock, 1); if (io.Routes[1].RouteId != first) io.Accept(1, io.Routes[1].RouteId); }
            var car = await CarAsync(rt, 1);
            Check(car.RouteId != first && car.GrantedStep > 0, $"真实内核：断线回来的车剩下的路和后车互相等，能认出来、换路接着走（停在 {car.LastConfirmed.CellIdx}，路线 {first} → {car.RouteId}，放行到第 {car.GrantedStep} 步，排队去 {car.PendingGoal}）");
        }
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed));
    }

    private sealed class StepClock : IClock
    {
        private DateTime _now = new(2026, 12, 25, 0, 0, 0, DateTimeKind.Utc);
        public DateTime UtcNow => _now;
        public void Step(int ms) => _now = _now.AddMilliseconds(ms);
    }

    /// <summary>本层算不算有车能干活：车载着自己的货刚停稳、还没放下，也算；货来历不明、作业在等人处理的不算</summary>
    public static async Task CanWorkAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync(cap: null);
        async Task<StrategyVehicle> LoadedAsync()
        {
            var ks = await s.Runtime.QueryAsync();
            ks = ks with { Vehicles = ks.Vehicles.Select(v => v.RmsId == 1 ? v with { State = VehicleState.Idle, RouteId = null, IdleConfirmed = true, Carrying = true, Load = LoadState.Loaded } : v).ToList() };
            return s.Builder.Compose(ks, DateTime.UtcNow).Vehicles.Single(v => v.RmsId == 1);
        }
        bool Works(StrategyVehicle v) => DispatchEligibility.CanWork(v, 80, s.Config.Charging);
        var stray = await LoadedAsync();
        check(!Works(stray) && !DispatchEligibility.IsCandidate(stray), "车上有货却没有作业：不算能干活，也不派新单");
        await s.AddJobAsync("J");
        var claim = await s.Store.TryClaimAsync("J", s.Store.Get("J")!.Version, 1, 0);
        long cv = claim.ClaimVersion;
        await s.Store.TransitionAsync("J", cv, JobStatus.Claimed, JobStatus.Dispatched, 0);
        await s.Store.TransitionAsync("J", cv, JobStatus.Dispatched, JobStatus.PickedUp, 0);
        var own = await LoadedAsync();
        check(s.Store.Get("J")!.Status == JobStatus.PickedUp && Works(own) && !DispatchEligibility.IsCandidate(own), "载着自己的货刚停稳、还没放下：本层算有车，不马上从别层叫车；这台车也不派新单");
        await s.Store.TransitionAsync("J", cv, JobStatus.PickedUp, JobStatus.ManualRequired, 0);
        var manual = await LoadedAsync();
        check(s.Store.Get("J")!.Status == JobStatus.ManualRequired && !Works(manual), "载着货等人处理：不算能干活");
    }

    public static async Task RunAsync(Action<bool, string> check)
    {
        await RouteAsync(check);
        await RetryAsync(check);
        await SubmitAsync(check);
        await LiftCellAsync(check);
        await using (var s = await Site.CreateAsync(cap: 0))
        {
            await s.AddJobAsync("A");
            await s.TickAsync(() => s.Coordinator.ReportsSnapshot().Any(r => r.Dispatch?.Skipped.Any(k => k.Reason == SkipReason.LayerFull) == true));
            check(s.Store.Get("A")!.Status == JobStatus.New, "真实内核：第 2 层没有名额，别层的车不派过去");

            var manual = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, World.Cell(2, 60));
            check(manual.Accepted, "真实内核：人工换层不受上限限制");
            var snap = await s.Builder.BuildAsync();
            check(snap.Vehicles.Single(v => v.RmsId == 1).HeadingLayers is [2] && new LayerCapacity(snap, s.Config.Layer) is var n && n.Count(2) == 1 && n.Count(1) == 2,
                "真实内核：人工换层途中的车，目标层算上，起始层离开前也还算；停着的维护车不算");
        }
        await using (var s = await Site.CreateAsync(cap: 1))
        {
            foreach (var id in new[] { "A", "B", "C", "D" }) await s.AddJobAsync(id);   // 四张单一台车排不下，要叫两台
            await s.TickAsync(() => s.Store.All().Any(j => j.ClaimedBy is not null));
            for (int i = 0; i < 10; i++) { await s.Coordinator.TickAsync((await s.Runtime.QueryAsync()).NowTick); await Task.Delay(50); }
            check(s.Store.All().Count(j => j.ClaimedBy is not null) == 1 && s.Store.Get("A")!.ClaimedBy is not null, "真实内核：上限 1、停着的 1 台维护车不占名额：放 1 台进去，别的单等名额");
        }
        await using (var s = await Site.CreateAsync(cap: null))
        {
            foreach (var id in new[] { "A", "B", "C", "D" }) await s.AddJobAsync(id);   // 四张单一台车排不下，要叫两台
            await s.TickAsync(() => s.Store.All().Count(j => j.ClaimedBy is not null) == 2);
            check(true, "真实内核：没设上限时两台车都派过去");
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
        // 派车和自动调车一起跑：没车的层有 3 张单，一共只来 1 台；4 张单来 2 台
        foreach (var (orders, cars) in new[] { (3, 1), (4, 2) })
            await using (var s = await Site.CreateAsync(cap: null, auto: true))
            {
                for (int i = 0; i < orders; i++) await s.AddJobAsync("J" + i);
                HashSet<int> Cars() => s.Store.All().Select(j => j.ClaimedBy).OfType<int>().ToHashSet();
                await s.TickAsync(() => Cars().Count == cars);
                var until = DateTime.UtcNow.AddSeconds(2.5);   // 自动调车每秒评估一次
                await s.TickAsync(() => DateTime.UtcNow > until);
                check(Cars().Count == cars, $"真实内核：没车的层有 {orders} 张单，派车和自动调车一共只来 {cars} 台");
            }
        // 车本来就停在桩上：不用移动，直接充电，开始和结束都要记
        await using (var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 100))))
        {
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService));
            string job = s.Store.All().Single(j => j.Kind == IntentKind.Charging && j.ClaimedBy == 1).JobId;
            check(s.Charges.SequenceEqual([$"开始 {job} 车1 C1 25"]), "真实内核：停在桩上原地充电，记下开始时的车、桩和电量");
            s.Telemetry.Report(1, 95, DateTime.UtcNow, 2);
            await s.TickAsync(() => s.Store.Get(job)!.Status == JobStatus.Completed);
            check(s.Charges.Last() == $"充完 {job} 95" && s.Charges.Count == 2, "真实内核：原地充电正常结束，记下结束电量");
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
        // 停用写进库、取消还没做就重启：重启后照样取消，去另一个桩
        await using (var s = await Site.CreateAsync(cap: null, chargers: two, charging: Fast))
        {
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.Dispatched));
            var old = s.Store.All().Single(j => j.Kind == IntentKind.Charging);
            var target = two.Single(c => c.Code == old.ChargerCode);
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.ChargingPoint(target.CellIdx), "坏桩"));
            await s.DisposeAsync();
            await using var again = await Site.CreateAsync(cap: null, chargers: two, charging: Fast, before: s);
            bool going = again.Store.Get(old.JobId)!.Status == JobStatus.Dispatched;
            await again.TickAsync(() => again.Store.All().Any(j => j.ChargerCode != target.Code && j.Kind == IntentKind.Charging && j.Status == JobStatus.Dispatched));   // 不比作业号：同一秒内重启会取到一样的号
            check(going && !again.Store.All().Any(j => j.ChargerCode == target.Code && JobRules.IsActive(j.Status)) && again.Coordinator.AlarmsSnapshot().All(a => !a.Contains("没有路能到")),
                "真实内核：停用充电位后还没取消就重启，重启后取消去该桩，派去另一个充电位");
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
            check(s.Charges.Contains($"打断 {job} 25"), "真实内核：充到一半离开充电位，也写上充电结束、算被打断：" + string.Join("，", s.Charges));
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

    private static readonly ChargingConfig Fast = new(Enabled: true, EvalPeriodSeconds: 0.05, MaxQueueLength: 0, CooldownTicks: 1);

    private sealed class Site : IAsyncDisposable
    {
        public required SiteRuntime Runtime; public required DispatchCoordinator Coordinator; public required StrategySnapshotBuilder Builder;
        public required InMemoryJobStore Store; public required StrategyConfig Config;
        public readonly HashSet<string> Unreadable = [];   // 这些作业的指令记录读不出来
        public string Reason = "测试：指令记录读不出来";
        public int Reads;   // 读指令记录失败了几次
        public DateTime? Now;   // 执行器看到的时间，不设就用真实时间
        public readonly List<(int? Rms, string Text)> ManualChecks = [];   // 写进报警记录的“需人工核对”
        public required InMemoryKernelStore Kernel;
        public required TelemetryStore Telemetry; public required List<string> Charges; public required FakeVehicles Vehicles; public required ChargeLog Jobs;
        private int _n;

        public static async Task<Site> CreateAsync(int? cap, bool auto = false, ChargerConfig? charger = null, ChargerConfig[]? chargers = null, ChargingConfig? charging = null, int debounce = 0, Site? before = null)
        {
            chargers ??= charger == null ? [] : [charger];
            var map = World.Map(3) with { TickMs = 100, Config = new KernelConfig(AutoRecoverOnReconnect: false) };
            map = map with { Cells = map.Cells.Select(c => chargers.Any(x => x.CellIdx == c.CellIdx) ? c with { Type = CellType.Charger } : c).ToArray() };
            var io = before?.Vehicles ?? new FakeVehicles();
            var model = new FourWayModelAdapter("m");
            var kernel = before?.Kernel ?? new InMemoryKernelStore();   // before = 重启前的：库和车接着用
            var rt = new SiteRuntime(map, [model], io, io, new SystemClock(), kernel);
            if (before is not null) await rt.RecoverAsync();
            foreach (var (id, cell) in new[] { (1, World.Cell(1, 100)), (2, World.Cell(1, 140)), (3, World.Cell(2, 190)) })
            {
                if (before is null) await rt.RegisterVehicleAsync(id, "m", new Pose(map.LayerOf(cell), cell, TravelAxis.Main));
                io.Report(id, map.LayerOf(cell), cell);
            }
            await rt.ManualAsync(new ManualCommand.EnterMaintenance(3, "检修", "测试"));
            var cfg = StrategyConfig.Default(map.ConfigVersion) with
            {
                Layer = new LayerConfig(AllowChangeLayer: true, MaxVehicles: cap is int n ? new Dictionary<int, int> { [2] = n } : null, DebounceSeconds: debounce),
            };
            if (auto)
                cfg = cfg with { Layer = cfg.Layer with { LayerRebalanceEnabled = true, AllowChangeLayerSoc = 45, ReservedLayers = [2], EvalPeriodSeconds = 1, DebounceSeconds = 0, MinStaySeconds = 0,
                    FreeParkingCells = new Dictionary<int, IReadOnlyList<int>> { [2] = [World.Cell(2, 45)], [3] = [World.Cell(3, 45)] } } };
            var telemetry = new TelemetryStore();
            foreach (int id in new[] { 1, 2, 3 }) telemetry.Report(id, chargers.Length > 0 && id == 1 ? 25 : 80, DateTime.UtcNow, 1);
            if (chargers.Length > 0) cfg = cfg with { Charging = charging ?? new ChargingConfig(Enabled: true) };
            var memory = before?.Store ?? new InMemoryJobStore("s");
            var charges = new List<string>();
            var store = new ChargeLog(memory, charges);
            var builder = new StrategySnapshotBuilder("s", rt, map, () => cfg, store, telemetry, [], chargers, () => DateTime.UtcNow);
            Site site = null!;
            var co = new DispatchCoordinator("s", cfg, map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, store, new KernelMoveGateway(rt), builder,
                new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => site?.Now ?? DateTime.UtcNow)
            {
                TasksOfJob = id => { if (!site.Unreadable.Contains(id)) return Task.FromResult<IReadOnlyList<DeviceTask>>([]); site.Reads++; throw new InvalidOperationException(site.Reason); },
                OnManualCheck = (car, text) => { site.ManualChecks.Add((car, text)); return Task.CompletedTask; },
            };
            return site = new Site { Kernel = kernel, Runtime = rt, Coordinator = co, Builder = builder, Store = memory, Config = cfg, Telemetry = telemetry, Charges = charges, Vehicles = io, Jobs = store };
        }

        public async Task<(ManualResult? Result, IReadOnlyList<int> LowSoc, IReadOnlyList<int> Redirected)> DisableAsync(ChargerConfig c) =>
            await Coordinator.DisableChargerAsync(c, () => Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.ChargingPoint(c.CellIdx), "坏桩")),
                (await Runtime.QueryAsync()).NowTick, "坏桩");

        /// <summary>这台车已经在桩上充电（作业 CHG-车号-0-1）</summary>
        public async Task ChargingAsync(int rms, double? soc = null)
        {
            if (soc is double x) Telemetry.Report(rms, x, DateTime.UtcNow, 2);
            var ks = await Runtime.QueryAsync();
            var at = new PoseGoal(1, ks.Vehicles.Single(v => v.RmsId == rms).LastConfirmed.CellIdx);
            Store.Restore(JobRecord.Rehydrate(new JobRecord { JobId = $"CHG-{rms}-0-1", Kind = IntentKind.Charging, Pickup = at, Dropoff = at, ChargerCode = "C1", OrderTimeUtc = DateTime.UtcNow },
                JobStatus.InService, 4, 1, 1, rms, $"s:CHG-{rms}-0-1:S1:C1", ks.NowTick, null, null, null));
        }

        /// <summary>2 号车手上有一张待人工的移位（作业 MOVE），解绑时写不进库，出错次数记在 Reads。1 号车离提升机近，不用绕过它</summary>
        public async Task ManualMoveAsync()
        {
            var at = new PoseGoal(1, World.Cell(1, 140));
            await Store.AddAsync(new JobRecord { JobId = "MOVE", Kind = IntentKind.Relocation, Pickup = at, Dropoff = at, OrderTimeUtc = DateTime.UtcNow });
            await Store.TryClaimAsync("MOVE", 1, 2, 0);
            await Coordinator.HoldForManualAsync("MOVE", 0, "测试", alarm: false);
            Jobs.BreakRelease = id => { if (id != "MOVE") return false; Reads++; return true; };
        }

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
                await Runtime.PumpAsync();   // 同正式宿主：机器忙时算路过期、排队的请求靠它重算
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
        public bool BreakAfterClaim, BreakRecord;
        public bool LoseClaim;   // 下一次认领没写进库
        public Func<string, bool>? BreakRelease;   // 返回 true = 放这张单时抛错
        public Func<string, bool>? BreakAdd;   // 返回 true = 建这个作业时抛错
        private bool _broken;
        public Task AddAsync(JobRecord job) => BreakAdd?.Invoke(job.JobId) == true ? Task.FromException(new InvalidOperationException("测试：作业写不进库")) : inner.AddAsync(job);
        public IReadOnlyList<JobRecord> All() => inner.All();
        public JobRecord? Get(string jobId)
        {
            if (!_broken) return inner.Get(jobId);
            _broken = false;
            throw new InvalidOperationException("测试：读取出错");
        }
        public Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick)
        {
            if (LoseClaim) { LoseClaim = false; return Task.FromResult(new ClaimResult(false, "测试：写库失败")); }
            (_broken, BreakAfterClaim) = (BreakAfterClaim, false);
            return inner.TryClaimAsync(jobId, expectedVersion, rmsId, nowTick);
        }
        public Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null) =>
            LoseWrite?.Invoke(to) == true ? Task.FromResult(false) : inner.TransitionAsync(jobId, claimVersion, from, to, nowTick, mutate);
        public Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason) => BreakRelease?.Invoke(jobId) == true ? Task.FromException<bool>(new InvalidOperationException("测试：放单写不进库")) : inner.ReleaseToPoolAsync(jobId, claimVersion, nowTick, reason);
        public Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick) => inner.CompleteAsync(jobId, claimVersion, nowTick);
        public Task AppendOutboxAsync(OutboxEvent e) => inner.AppendOutboxAsync(e);
        public Task ChargeStartedAsync(JobRecord job, double? soc) { log.Add($"开始 {job.JobId} 车{job.ClaimedBy} {job.ChargerCode} {soc}"); return Task.CompletedTask; }
        public Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => inner.AddEvasionStatsAsync(day, rows);
        public Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => inner.SetEvasionAdviceAsync(day, rows);
        public Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since) => inner.LoadEvasionStatsAsync(since);
        public Task ChargeEndedAsync(string jobId, double? soc, bool finished)
        {
            log.Add($"{(finished ? "充完" : "打断")} {jobId} {soc}");
            return BreakRecord ? Task.FromException(new InvalidOperationException("测试：充电记录写不进库")) : Task.CompletedTask;
        }
    }

    /// <summary>会出错的内核存储：Broken = 车写不进；BrokenCar = 只有这台车写不进；NoCommit = 新路线写不进；LateCommit = 下一条新路线报超时，之后 ApplyLate 才真正写进去；RouteIds = 还能取几个路线号</summary>
    public class FlakyStore : System.Reflection.DispatchProxy
    {
        public readonly InMemoryKernelStore Inner = new();
        private VehicleWrite? _late;
        public volatile bool Broken, LateCommit, NoCommit; public int RouteIds = int.MaxValue; public int BrokenCar;
        public static FlakyStore Create(out IKernelStore port) => (FlakyStore)(object)(port = Create<IKernelStore, FlakyStore>());
        public void ApplyLate() => Inner.SaveVehicleAsync(_late!);
        /// <summary>（接口名，车号）→ 这次写库怎么样：返回空照常；Task 出错或一直没结果由用例给</summary>
        public Func<string, int, Task?>? Fault;
        private static int CarOf(object? arg) => arg switch { VehicleWrite w => w.RmsId, Lease l => l.OwnerRmsId, int id => id, _ => 0 };
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
        {
            if (m!.ReturnType == typeof(Task) && args is { Length: > 0 } && Fault?.Invoke(m.Name, CarOf(args[0])) is { } fault) return After(fault, m, args);
            if (args is [VehicleWrite w])
            {
                if (Broken || w.RmsId == BrokenCar) return Task.FromException(new TimeoutException("测试：库写不进"));
                bool commit = w.Snapshot.Route is { } r && Inner.Vehicles.GetValueOrDefault(w.RmsId)?.Route?.RouteId != r.RouteId;   // 带着库里还没有的路线
                if (NoCommit && commit) return Task.FromException(new TimeoutException("测试：路线写不进"));
                if (LateCommit && commit) { LateCommit = false; _late = w; return Task.FromException(new TimeoutException("测试：写库超时")); }
            }
            if (m.Name == nameof(IKernelStore.TakeRouteSeqAsync) && RouteIds != int.MaxValue)
                return RouteIds-- <= 0 ? Task.FromException<(long, int)>(new TimeoutException("测试：取不到路线号")) : Task.FromResult((++Inner.RouteSeq, 1));
            lock (Inner) return m.Invoke(Inner, args);
        }

        /// <summary>卡住的写放开以后真正写进去</summary>
        private async Task After(Task fault, System.Reflection.MethodInfo m, object?[] args)
        {
            await fault;
            lock (Inner) m.Invoke(Inner, args);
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
        public Task InvalidateCommandsAsync(int rmsId, string requestId, bool offlineByHand, CancellationToken ct = default) => Task.CompletedTask;
        public void Accept(int id, string route) => TaskProgress?.Invoke(new(id, route, KernelTaskStatus.Accepted));
        public void Finish(int id, string route) => TaskProgress?.Invoke(new(id, route, KernelTaskStatus.Completed, Routes[id].LastStep));
        public void Connect(int id, bool on) { if (on) Online?.Invoke(new(id)); else Offline?.Invoke(new(id)); }
        public void Idle(int id, int cell) => IdleConfirmed?.Invoke(new(id, cell, true, false));
        public event Action<VehicleIdleConfirmed>? IdleConfirmed;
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
