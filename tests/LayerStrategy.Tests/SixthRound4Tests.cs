using Kean.Infrastructure.Connection.Kernel.FourWay;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Rules;

/// <summary>第六轮第 4 轮：人停用车、停用提升机、等提升机的提示，已并进全套。参数 round6-4 单独跑</summary>
static partial class EvasionTests
{
    public static IEnumerable<Func<Task>> Round64Cases(Action<bool, string> check) => [() => DisabledOnTheWayAsync(check), () => DisabledLiftAsync(check), () => LiftHintAsync(check)];

    /// <summary>车停着等提升机，停够 3 拍才提示：写明哪台、有没有报故障；被车挡着的先写哪台车；不等了提示就没了</summary>
    private static async Task LiftHintAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Up[1][0]]);
        int lift = s.LiftId;
        await s.AddAsync(1, At(8, 4));
        var (store, co) = s.StartDispatch(null);
        await s.JobAsync("OUT", Up[1][0], Line[1]);
        await s.RunAsync(() => store.Get("OUT")!.Status == JobStatus.Dispatched && s.Car(1).RouteId is not null, 10);
        s.Hold.Add(1);
        await s.RunAsync(() => false, 3);
        s.WaitLift = _ => (lift, 0);
        await s.RunAsync(() => false, 1);
        await s.RunAsync(() => false, 4);
        var wait = co.WaitsSnapshot().GetValueOrDefault("OUT");
        s.WaitLift = _ => (lift, 150);
        await s.RunAsync(() => false, 1);
        var bad = co.WaitsSnapshot().GetValueOrDefault("OUT");
        s.WaitLift = null;
        s.Hold.Clear();
        await s.RunAsync(() => false, 3);
        var none = co.WaitsSnapshot().GetValueOrDefault("OUT");
        check(wait is { Code: TaskWait.LiftWait, Lift.Length: > 0, Fault: null } && bad is { Code: TaskWait.LiftFault, Fault: 150 } && bad.Lift == wait.Lift && none?.Code is not (TaskWait.LiftWait or TaskWait.LiftFault) && co.AlarmsSnapshot().All(a => !a.Contains("提升机")),
            $"停着等提升机：任务上写明哪台（{Text(wait)}，提升机 {wait?.Lift}），报着故障的写明故障码（{Text(bad)}，{bad?.Fault}），只提示不报警，不等了就没了（{Text(none)}）");
    }

    /// <summary>车还没取到货就被人停用（或者坏了），本层另有一台空车：这一单应该放回，换那台去做</summary>
    private static async Task DisabledOnTheWayAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync([Down[0][4]]);
        await s.AddAsync(1, At(0, 4));
        await s.AddAsync(2, At(8, 4));
        var (store, co) = s.StartDispatch(null);
        s.ReportIdle = true;
        await s.JobAsync("A", Down[0][4], Line[1]);
        await s.RunAsync(() => store.Get("A")!.ClaimedBy is not null, 20);
        int first = store.Get("A")!.ClaimedBy!.Value;
        await s.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(first, "人工停用", "测试"));
        await s.RunAsync(() => false, 120);
        check(store.Get("A") is { } j && j.ClaimedBy == 3 - first, $"去取货路上停用车 {first}，另一台空着：换另一台去做（2 分钟后 {store.Get("A")!.Status} 车{store.Get("A")!.ClaimedBy}，提示 {Text(co.WaitsSnapshot().GetValueOrDefault("A"))}）");
    }

    /// <summary>T_DEVICE_MAIN 里停用一台提升机再重启：它的轿厢格还得算提升机格（不然车能开进井道），别的提升机编号不能变（重启前没做完的换层按编号接着做）</summary>
    private static async Task DisabledLiftAsync(Action<bool, string> check)
    {
        async Task<string> LiftsAsync(bool enabled)
        {
            LiftMaps.Rows = [.. new[] { (15001, 2), (15002, 4) }.Select(x => new KernelLiftDeviceModel { DeviceId = x.Item1.ToString(), Enabled = enabled || x.Item1 != 15001, Params = $$"""{"coord1":"01-0{{x.Item2}}-01","coord2":"02-0{{x.Item2}}-01"}""" })];
            var map = await new LegacyDictConfigAdapter(System.Reflection.DispatchProxy.Create<ISiteMapService, LiftMaps>(), new KernelOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<LegacyDictConfigAdapter>.Instance).BuildSiteMapOptionsAsync(new SiteMapOptions());
            return string.Join("，", map.Lifts.Select(l => $"{l.Id}={l.DeviceId}"));
        }
        string on = await LiftsAsync(true), off = await LiftsAsync(false);
        check(on == "1=15001，2=15002" && off == on, $"页面停用一台提升机再重启：它还在提升机清单里，别的编号不变（都启用 {on}；停用 15001 后 {off}）");

        // 参数配错的跳过，也占着号
        LiftMaps.Rows = [new() { DeviceId = "15001", Enabled = true, Params = "坏的" }, new() { DeviceId = "15002", Enabled = false, Params = """{"coord1":"01-02-01","coord2":"02-02-01"}""" }, new() { DeviceId = "X", Enabled = true, Params = "{}" }];
        var bad = (await new LegacyDictConfigAdapter(System.Reflection.DispatchProxy.Create<ISiteMapService, LiftMaps>(), new KernelOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<LegacyDictConfigAdapter>.Instance).BuildSiteMapOptionsAsync(new SiteMapOptions())).Lifts;
        check(bad is [{ Id: 2, DeviceId: 15002, Disabled: true }], $"参数配错的提升机照旧跳过，但占着号，别的不往前挪（{string.Join("，", bad.Select(l => $"{l.Id}={l.DeviceId}{(l.Disabled ? "停用" : "")}"))}）");

        // 停用、启用不换地图：地图摘要一样，不用重新发布；轿厢格还是提升机格。停用的配错了层也起得来
        var cells = Enumerable.Range(1, 2).SelectMany(z => Enumerable.Range(1, 3).Select(x => new KernelWcsCellModel { CellCode = $"{z:00}-{x:00}-01", FZ = z, FX = x, FY = 1, CellType = 10, GroupDirection = "LR" })).ToList();
        SiteMapBuilder.Built Map(bool disabled, int top = 2) => SiteMapBuilder.Build(cells, [], new SiteMapOptions { Lifts = [new LiftOptions { Id = 1, Code = "LIFT-15001", X = 1, Y = 1, Layers = [1, top], DeviceId = 15001, Disabled = disabled }] }, new FourWayModelAdapter("m"));
        var (plain, shut) = (Map(false), Map(true));
        bool broken = false;
        try { Map(false, 9); } catch (InvalidOperationException) { broken = true; }
        check(plain.Hash.SequenceEqual(shut.Hash) && shut.Map.LiftCells().SetEquals(plain.Map.LiftCells()) && broken && Map(true, 9).Map.LiftCells().Count == 1, "停用提升机：地图摘要不变，轿厢格照样算提升机格；启用着的配错层拒绝启动，停用的只跳过那一层");
    }

    private sealed partial class Site { public int LiftId => _map.Facilities!.First(f => f.Kind == ResourceKind.Lift).Id; }

    public class LiftMaps : System.Reflection.DispatchProxy
    {
        public static IReadOnlyList<KernelLiftDeviceModel> Rows = [];
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) => m!.Name switch
        {
            nameof(ISiteMapService.LoadLiftDevicesAsync) => Task.FromResult(Rows),
            nameof(ISiteMapService.LoadDevicesAsync) => Task.FromResult<IReadOnlyList<KernelLiftDeviceModel>>([]),
            _ => throw new NotSupportedException(m.Name),
        };
    }
}

static partial class StandoffTests
{
    public static IEnumerable<Func<Task>> Round64Cases(Action<bool, string> check) => [() => StopLiftRunningAsync(check), () => StopLiftAtStartAsync(check)];

    /// <summary>运行中停用提升机：占着它、还没开到提升机口的车当场换另一台；已经在口里的照常乘。启用以后又能乘</summary>
    private static async Task StopLiftRunningAsync(Action<bool, string> check)
    {
        int from = At(1, 9, 3), to = At(2, 9, 3);
        HashSet<int> Cabins(int lift) => lift == 1 ? [At(1, 2, 0), At(2, 2, 0)] : [At(1, 4, 1), At(2, 4, 1)];
        foreach (bool inside in new[] { false, true })
        {
            await using var s = await Site.CreateAsync();
            // 前面一台车先不走，来车只放行到它后面，还没批进提升机口
            await s.AddAsync(2, At(1, 6, 3));
            s.Hold.Add(2);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 2, At(1, 6, 1), requestId: "ASIDE");
            await s.AddAsync(1, from);
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, to, requestId: "UP");
            await s.UntilAsync(() => false, 3);
            int used = await s.LiftOwnerAsync(1) == 1 ? 1 : 2;
            if (inside) { s.Hold.Clear(); await s.UntilAsync(() => s.Car(1).InLift, 60); }
            bool held = await s.LiftOwnerAsync(used) == 1 && s.Car(1).InLift == inside;
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(used), "页面停用提升机"));
            s.Hold.Clear();
            bool there = await s.UntilAsync(() => s.Cell(1) == to, 200);
            bool rode = s.Visited.Any(v => Cabins(used).Contains(v.Cell)), other = s.Visited.Any(v => Cabins(3 - used).Contains(v.Cell));
            check(held && there && rode == inside && other != inside, $"运行中停用提升机 {used}，车{(inside ? "已经在提升机口：照常乘它" : "占着它还在路上：换另一台乘")}（到了 {there}，乘了停用的 {rode}，乘了另一台 {other}）" + await s.WhyAsync());
            if (inside) continue;
            // 另一台也停用：没有路；启用回来就走
            s.LiftDone(1, 1); s.LiftDone(1, 2);
            await s.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(3 - used), "页面停用提升机"));
            await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, from, requestId: "DOWN");
            await s.UntilAsync(() => false, 30);
            bool stays = s.Cell(1) == to;
            await s.Runtime.ManualAsync(new ManualCommand.ReleaseResourceQuarantine(Resource.Lift(used)));
            check(stays && await s.UntilAsync(() => s.Cell(1) == from, 200), $"提升机都停用时不动，启用一台就接着走（停用时在原地 {stays}，车在 {s.Cell(1)}）" + await s.WhyAsync());
        }
    }

    /// <summary>停用着提升机启动：按 T_DEVICE_MAIN 停用它，人工移车开不进它的轿厢格；下次启动时启用了，就解除</summary>
    private static async Task StopLiftAtStartAsync(Action<bool, string> check)
    {
        await using var s = await Site.CreateAsync();
        await s.AddAsync(1, At(1, 9, 3));
        LiftOptions[] Lifts(bool off) => [new() { Id = 1, Disabled = off }, new() { Id = 2 }];
        await Kean.Domain.Kernel.Services.KernelSessionFactory.SyncLiftsAsync(s.Runtime, Lifts(true));
        await Kean.Domain.Kernel.Services.KernelSessionFactory.SyncLiftsAsync(s.Runtime, Lifts(true));   // 库里留着停用记录，再启动一次
        int Stopped() => s.Runtime.QueryAsync().Result.Leases.Count(l => l.Status == LeaseStatus.Quarantined && l.Resource == Resource.Lift(1));
        bool one = Stopped() == 1;
        var res = await s.Runtime.SubmitMoveAsync(MoveAdmission.Manual, 1, At(1, 2, 0), requestId: "IN");
        await s.UntilAsync(() => false, 60);
        bool outside = s.Cell(1) != At(1, 2, 0);
        await Kean.Domain.Kernel.Services.KernelSessionFactory.SyncLiftsAsync(s.Runtime, Lifts(false));
        check(one && outside && !res.Accepted && Stopped() == 0, $"停用着提升机启动：内核里也停用，人工移车开不进它的轿厢格（{res.Message}，车在 {s.Cell(1)}）；启用后再启动就解除" + await s.WhyAsync());
    }
}

static partial class KernelTests
{
    public static IEnumerable<Func<Task>> Round64Cases(Action<bool, string> check) => [() => StoppedChargingAsync(check)];

    /// <summary>去充电路上停用车：还没到桩的充电作业作废，桩让出来；电量低得开不动的不作废，启用后接着去</summary>
    private static async Task StoppedChargingAsync(Action<bool, string> check)
    {
        foreach (double soc in new[] { 15.0, 4.0 })
        {
            await using var s = await Site.CreateAsync(cap: null, charger: new ChargerConfig("C1", 1, World.Cell(1, 60)));
            s.Coordinator.SetPlanned(new Dictionary<int, PlannedCargo>(), new Dictionary<int, PlannedCargo>());
            await s.TickAsync(() => s.Store.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.Dispatched));
            var job = s.Store.All().Single(j => j.Kind == IntentKind.Charging);
            s.Telemetry.Report(1, soc, DateTime.UtcNow, 2);
            await s.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(1, "人工停用", "测试"));
            var until = DateTime.UtcNow.AddSeconds(2);
            await s.TickAsync(() => s.Store.Get(job.JobId)!.Status == JobStatus.Cancelled || DateTime.UtcNow > until);
            bool gone = s.Store.Get(job.JobId)!.Status == JobStatus.Cancelled;
            check(job.ClaimedBy == 1 && gone == soc > 10, $"去充电路上停用车（电量 {soc}%）：{(soc > 10 ? "作业作废，桩让出来" : "电量太低，不作废，启用后接着去")}（{s.Store.Get(job.JobId)!.Status}）");
        }
    }
}
