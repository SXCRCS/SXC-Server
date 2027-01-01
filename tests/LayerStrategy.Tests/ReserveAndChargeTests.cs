using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Reflection;

/// <summary>保留层一直要有 1 台车；人工去充电和自动同一规则；充电改状态写库慢、认领关不掉时不重复记、不提前放。单独跑：参数 reserve</summary>
static partial class KernelTests
{
    private static readonly DateTime T0 = new(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc);

    public static Func<Task>[] ReserveCases(Action<bool, string> check) =>
    [
        () => { ReserveDispatch(check); return Task.CompletedTask; },
        () => ReserveCommitAsync(check),
        () => { ReserveRefill(check); return Task.CompletedTask; },
        () => { ReserveCharging(check); return Task.CompletedTask; },
        () => { EachChargerEnergy(check); return Task.CompletedTask; },
        () => ReserveConfigAsync(check),
        () => GoChargeAsync(check),
        () => SlowConfirmAsync(check),
        () => SlowEndAsync(check),
        () => SlowEveryWriteAsync(check),
        () => StuckClaimAsync(check),
        () => EndBeforeConfirmAsync(check),
        () => KeepClosingAsync(check),
        () => InPlaceLogAsync(check),
        () => CrossLayerAsync(check),
        () => UnknownSocAsync(check),
        () => EvasionTests.ChargeLeaveAsync(check),
    ];

    private static StrategyVehicle SocCar(int id, int layer, double soc, DateTime? at = null) => World.Car(id, layer) with { Energy = new EnergySample(soc, at ?? T0, 1) };

    /// <summary>派车：别的层的单叫不走保留层最后 1 台能干活的车</summary>
    private static void ReserveDispatch(Action<bool, string> check)
    {
        var cfg = StrategyConfig.Default() with { Layer = new LayerConfig(AllowChangeLayer: true, ReservedLayers: [1, 3]) };
        AssignmentResult Run(StrategyVehicle[] cars, params StrategyJob[] jobs)
        {
            var snap = World.Snap(T0, cars, jobs);
            return new StrictOrderDispatchPolicy(cfg).Assign(snap, new FakePlanner(), snap.Budget);
        }
        static bool Kept(AssignmentResult r, string job) => r.Skipped.Single(x => x.JobId == job) is { Reason: SkipReason.LayerChangeHeld, Detail: { } why } && why.Contains("第 1 层是保留层");
        var one = World.Car(1, 1);
        var r = Run([one], World.Job("A", 2, T0));
        check(r.Assignments.Count == 0 && Kept(r, "A"), "保留层只剩 1 台车：没单也不去做别的层的单，跳过原因写明是保留层");
        check(Run([one], World.Job("A", 1, T0)).Assignments.Count == 1, "保留层只剩 1 台车：本层的单照做");
        r = Run([one], World.Job("A", 2, T0) with { Priority = int.MaxValue });
        check(r.Assignments.Count == 0 && Kept(r, "A"), "有车驮着货在等的单、急单，也叫不走保留层最后 1 台");
        r = Run([one, World.Car(2, 1)], World.Job("A", 2, T0), World.Job("B", 4, T0.AddSeconds(1)));
        check(r.Assignments.Count == 1 && Kept(r, r.Assignments[0].JobId == "A" ? "B" : "A"), "保留层有 2 台车、别的两层各来一单：同一轮只叫走 1 台，另一单写明原因");
        check(Run([World.Car(5, 5)], World.Job("A", 2, T0)).Assignments.Count == 1, "不是保留层的，最后 1 台照样叫得走");
        check(Run([one, World.Car(2, 1) with { State = VehicleState.Fault }], World.Job("A", 2, T0)).Assignments.Count == 0
            && Run([one, World.Car(2, 1) with { State = VehicleState.Working, ActivePurpose = DispatchPurpose.Charging, ActiveClaimJobId = "CHG-2" }], World.Job("A", 2, T0)).Assignments.Count == 0,
            "保留层另一台车故障、在充电：能干活的只剩这 1 台，不叫走");
        check(Run([one, World.Car(2, 4) with { State = VehicleState.Working, RouteId = "r", ActiveClaimJobId = "X", HeadingLayers = [1] }], World.Job("A", 2, T0)).Assignments.Count == 1, "保留层已有车正在过来：可以叫走 1 台");
        check(Run([World.Car(3, 3)], World.Job("A", 2, T0)).Assignments.Count == 0, "可以配多个保留层");
    }

    /// <summary>派车算的时候保留层有 2 台车，提交前另一台停用了：剩下这台不叫走</summary>
    private static async Task ReserveCommitAsync(Action<bool, string> check)
    {
        foreach (bool lose in new[] { true, false })
        {
            Rig s = null!;
            bool once = true;
            int picked = 0;
            await using var rig = s = await Rig.CreateAsync([], new ChargingConfig(Enabled: false), reserved: [1], debounce: 0, computed: r =>
            {
                if (!once || r.Assignments.Count == 0) return;
                once = false;
                picked = r.Assignments[0].RmsId;
                if (lose) s.DisableAsync(3 - picked).GetAwaiter().GetResult();
            });
            await s.Store.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(2, World.Cell(2, 60)), Dropoff = new PoseGoal(2, World.Cell(2, 80)), OrderTimeUtc = DateTime.UtcNow });
            await s.RunAsync(() => picked > 0);
            await s.RunAsync(null, 600);
            var why = s.Coordinator.ReportsSnapshot().SelectMany(r => r.Notes).FirstOrDefault(n => n.Contains("保留层"));
            check(lose ? s.Store.Get("A") is { Status: JobStatus.New, ClaimedBy: null } && why is not null : s.Store.Get("A") is { ClaimedBy: not null },
                $"保留层 2 台车，算完{(lose ? "以后另一台停用了：剩下这台不叫走" : "没变化：照常叫走 1 台")}（{s.Store.Get("A")!.Status}，{why}）");
        }
    }

    /// <summary>自动调车：保留层没车必须补 1 台，不算让不让得起</summary>
    private static void ReserveRefill(Action<bool, string> check)
    {
        string Moves(StrategyVehicle[] cars, StrategyJob[] jobs, int[]? reserved = null, Dictionary<int, int>? caps = null, int seconds = 60, int inFlight = 0)
        {
            var layer = new LayerConfig(AllowChangeLayer: true, LayerRebalanceEnabled: true, AllowChangeLayerSoc: 45, MaxVehiclesPerLayer: 7, ReservedLayers: reserved ?? [1], MaxVehicles: caps,
                FreeParkingCells: Enumerable.Range(1, 6).ToDictionary(l => l, l => (IReadOnlyList<int>)[World.Cell(l, 5), World.Cell(l, 6), World.Cell(l, 7)]));
            var p = new DefaultLayerRebalancePolicy(StrategyConfig.Default() with { Layer = layer, Charging = new ChargingConfig(Enabled: true) }, World.Map(6));
            var m = new LayerRebalanceMemory();
            LayerRebalanceResult At(int s) => p.Advise(World.Snap(T0.AddSeconds(s), [.. cars.Select(c => c with { Energy = c.Energy! with { SampleUtc = T0.AddSeconds(s) } })], jobs), m, inFlight);
            At(0);
            return string.Join(" ", At(seconds).Advices.Select(a => $"{a.RmsId}:{a.FromLayer}>{a.ToLayer}"));
        }
        StrategyVehicle C(int id, int layer) => SocCar(id, layer, 80);
        StrategyJob[] Jobs(params (int Layer, int Count)[] n) => [.. n.SelectMany(x => Enumerable.Range(0, x.Count).Select(i => World.Job($"L{x.Layer}-{i}", x.Layer, T0) with { PreconditionsMet = false }))];

        check(Moves([C(1, 4), C(2, 4)], []) == "1:4>1", "保留层没车、又没有单：从有 2 台闲车的层补 1 台");
        check(Moves([C(1, 4), C(2, 4)], [], seconds: 59) == "", "保留层没车：连续满 60 秒才补");
        check(Moves([C(1, 3), C(2, 3), C(3, 5), C(4, 5)], Jobs((3, 4), (5, 2))) == "3:5>1", "别的层都有单：从摊单最少的层补，不算让不让得起");
        check(Moves([C(1, 2), C(2, 2), C(3, 6)], Jobs((2, 1))) == "3:6>1", "有没单的层：先从没单的层补，远一点也从那里来");
        check(Moves([C(1, 2), C(2, 3)], Jobs((2, 1)), reserved: [1, 3]) == "", "只剩 1 台又有单的层不调，别的保留层的最后 1 台也不调");
        var gone = C(9, 1) with { State = VehicleState.Offline };
        check(Moves([gone, C(1, 4)], []) == "1:4>1" && Moves([gone, C(1, 4)], [], caps: new() { [1] = 1 }) == "", "保留层只有 1 台离线的车：照样补 1 台；到了每层上限就不补");
        var charging = SocCar(9, 1, 25) with { State = VehicleState.Idle, ActiveClaimJobId = "CHG-9", ActivePurpose = DispatchPurpose.Charging };
        check(Moves([charging, C(1, 4)], []) == "", "保留层唯一的车在本层桩上充电：还算有车，不用补");
        check(Moves([C(1, 4), C(2, 4), C(3, 4)], Jobs((6, 9)), inFlight: 1) == "1:4>1", "同时在途只剩 1 个名额：先补没车的保留层，再管单多的层");
    }

    /// <summary>跨层充电：保留层最后 1 台车留在本层充</summary>
    private static void ReserveCharging(Action<bool, string> check)
    {
        List<ChargingAdvice> Run(ChargerView[] chargers, params StrategyVehicle[] cars) =>
            [.. new DefaultChargingPolicy(StrategyConfig.Default() with { Layer = new LayerConfig(AllowChangeLayer: true, ReservedLayers: [1]), Charging = new ChargingConfig(Enabled: true, MaxQueueLength: 0) })
                .Advise(World.Snap(T0, cars, []) with { Chargers = chargers }, new FakePlanner(), ChargingMemory.Empty)];
        static ChargerView At(string code, int layer, int cell = 0, int? by = null) => new(code, layer, World.Cell(layer, cell), TravelAxis.Cross, true, by, 0);
        string Go(List<ChargingAdvice> r) => string.Join(" ", r.Where(a => a.ChargerCode is not null).Select(a => $"{a.RmsId}:{a.ChargerCode}"));

        var r = Run([At("C2", 2)], SocCar(1, 1, 50));
        check(Go(r) == "" && r is [{ Level: ChargingLevel.Unreachable, Hint: TaskWait.ChargeNone, Reason: var why }] && why.Contains("保留层"), "保留层最后 1 台车 50%、本层没有桩：不跨层去充，写明原因");
        check(Go(Run([At("C2", 2)], SocCar(1, 1, 25))) == "1:C2", "电量低于低电量线、本层没有能用的桩：允许跨层，免得没电停在那");
        check(Go(Run([At("C1", 1), At("C2", 2)], SocCar(1, 1, 25))) == "1:C1" && Go(Run([At("C1", 1), At("C2", 2)], SocCar(1, 1, 50))) == "1:C1", "本层有能用的桩：就在本层充");
        check(Go(Run([At("C2", 2), At("C3", 3)], SocCar(1, 1, 50), SocCar(2, 1, 50))) == "1:C2", "保留层两台车都想去别的层充：一轮只走 1 台");
        var busy = SocCar(2, 1, 40) with { ActiveClaimJobId = "CHG-2", ActivePurpose = DispatchPurpose.Charging };
        check(Go(Run([At("C1", 1, 102, 2), At("C2", 2)], SocCar(1, 1, 50), busy)) == "1:C2", "本层桩上还有车在充：算这一层有车，另一台可以跨层去充");
        check(Go(Run([At("C2", 2)], SocCar(1, 3, 50))) == "1:C2", "不是保留层的不受限");
    }

    /// <summary>选到哪个桩就按哪个桩算电量，不够看下一个</summary>
    private static void EachChargerEnergy(Action<bool, string> check)
    {
        string Go(double nearWh, double farWh, params StrategyVehicle[] cars)
        {
            ChargerView[] chargers = [new("C1", 1, World.Cell(1, 0), TravelAxis.Cross, true, null, 0), new("C2", 2, World.Cell(2, 0), TravelAxis.Cross, true, null, 0)];
            var cfg = StrategyConfig.Default() with { Layer = new LayerConfig(AllowChangeLayer: true), Charging = new ChargingConfig(Enabled: true, MaxQueueLength: 0) };
            var r = new DefaultChargingPolicy(cfg).Advise(World.Snap(T0, cars, []) with { Chargers = chargers }, new WhPlanner(c => c == World.Cell(1, 0) ? nearWh : farWh), ChargingMemory.Empty);
            return string.Join(" ", r.Select(a => $"{a.RmsId}:{(a.Level == ChargingLevel.Unreachable ? "去不了" : a.ChargerCode)}"));
        }
        // 1 台车 8% = 160Wh；到桩能耗按 1.5 倍估
        check(Go(10, 200, SocCar(1, 1, 7), SocCar(2, 1, 8)) == "1:C1 2:去不了", "近的桩被前一台车选走、远的桩开不到：不派过去，免得半路没电：" + Go(10, 200, SocCar(1, 1, 7), SocCar(2, 1, 8)));
        check(Go(200, 10, SocCar(1, 1, 8)) == "1:C2", "先看的桩开不到：接着看下一个能开到的桩");
        check(Go(200, 200, SocCar(1, 1, 8)) == "1:去不了", "哪个桩都开不到：等人处理");
    }

    /// <summary>到各桩的耗能由用例给</summary>
    private sealed class WhPlanner(Func<int, double> wh) : ITrialPlanner
    {
        public TrialResult Plan(int rmsId, Pose from, PoseGoal goal, MotionContext ctx, int startTick, SearchLimit limit) => throw new NotSupportedException();
        public TrialResult StaticDuration(string modelId, double multiplier, Pose from, PoseGoal goal, MotionContext ctx, SearchLimit limit) => new(TrialStatus.Ok, 1, 1, new Pose(goal.Layer, goal.CellIdx, TravelAxis.Main), wh(goal.CellIdx), 1);
        public JobTrialResult PlanJob(JobTrialRequest request, SearchLimit limit) => throw new NotSupportedException();
        public long? LowerBoundTicks(int rmsId, Pose from, PoseGoal goal, LoadState load) => throw new NotSupportedException();
        public long? JobLowerBoundTicks(JobTrialRequest request) => throw new NotSupportedException();
    }

    /// <summary>保留层的配置：写了以它为准，[] = 没有，没写沿用旧字典（假字典里是 1、2、3 层）</summary>
    private static async Task ReserveConfigAsync(Action<bool, string> check)
    {
        async Task<string> LoadAsync(string json)
        {
            var kernel = new ConfigurationBuilder().AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json))).Build().GetSection("Kernel");
            var options = kernel.Get<KernelOptions>()!.KeepEmptyList(kernel);
            var lc = await new LegacyDictConfigAdapter(DispatchProxy.Create<ISiteMapService, ConfigTests.FakeMaps>(), options, NullLogger<LegacyDictConfigAdapter>.Instance)
                .BuildLayerConfigAsync(new LayerConfig(AllowChangeLayer: true, LayerRebalanceEnabled: true), World.Map(5), null!);
            return string.Join(",", Enumerable.Range(1, 5).Where(lc.Reserved));
        }
        check(await LoadAsync("""{"Kernel":{"Layer":{"ReservedLayers":[2,4,9]}}}""") == "2,4", "保留层配了多层：以配置为准，不看旧字典；不在地图上的不生效");
        check(await LoadAsync("""{"Kernel":{"Layer":{"ReservedLayers":[]}}}""") == "", "保留层写 []：没有保留层");
        check(await LoadAsync("""{"Kernel":{"Layer":{"DebounceSeconds":60}}}""") == "1,2,3" && await LoadAsync("""{"Kernel":{"Layer":{"ReservedLayers":null}}}""") == "1,2,3", "保留层没写或写 null：沿用旧字典 reservedVehicleLayer");
        string file = Path.Combine(AppContext.BaseDirectory, "../../../../../RCS.Presentation.Rest/appsettings.json");
        if (File.Exists(file)) check(await LoadAsync(File.ReadAllText(file)) == "1", "appsettings.json 里的保留层是第 1 层");
    }

    /// <summary>人工去充电：跨层的限制和自动充电一样，去不了时告诉点的人为什么</summary>
    private static async Task GoChargeAsync(Action<bool, string> check)
    {
        ChargerConfig other = new("C2", 2, World.Cell(2, 60)), here = new("C1", 1, World.Cell(1, 100));   // C1 = 1 号车停的格
        async Task<(bool Done, string Message)> GoAsync(ChargerConfig[] chargers, double soc, bool cross = true, int[]? reserved = null, double first = 90, bool firstCharging = false)
        {
            await using var s = await Rig.CreateAsync(chargers, new ChargingConfig(Enabled: true, MaxQueueLength: 0, CrossLayerCharge: cross), reserved);
            s.Telemetry.Report(1, first, DateTime.UtcNow, 2);
            s.Telemetry.Report(2, soc, DateTime.UtcNow, 2);
            if (firstCharging) await s.ChargingAsync(1, "C1");
            await s.RunAsync(() => s.Coordinator.Recovered);
            return await s.Coordinator.GoChargeAsync(2);
        }
        var r = await GoAsync([other], 80);
        check(!r.Done && r.Message.Contains("60%"), "人工去充电：本层没有桩、电量 80%，不坐提升机去别的层充：" + r.Message);
        r = await GoAsync([other], 50);
        check(r.Done && r.Message.Contains("C2"), "人工去充电：本层没有桩、电量 50%，可以跨层：" + r.Message);
        r = await GoAsync([other], 50, cross: false);
        check(!r.Done && r.Message.Contains("跨层充电没有打开"), "人工去充电：跨层充电开关关着，不跨层：" + r.Message);
        r = await GoAsync([other], 50, reserved: [1], first: 4);
        check(!r.Done && r.Message.Contains("保留层"), "人工去充电：保留层最后 1 台车不跨层：" + r.Message);
        r = await GoAsync([here], 25, first: 40, firstCharging: true);
        check(!r.Done && r.Message.Contains("让桩") && r.Message.Contains("自动去充"), "人工去充电：本层桩被占、电量低，说明桩上的车充够了会让：" + r.Message);
        r = await GoAsync([here], 50, first: 40, firstCharging: true);
        check(!r.Done && !r.Message.Contains("让桩"), "人工去充电：电量不低，桩上的车不会为它让，不这么说：" + r.Message);
    }

    /// <summary>到桩确认那次写库慢：业务桥每半秒又来确认一次，充电开始只记一次；没写进库、重新确认的也不再记</summary>
    private static async Task SlowConfirmAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 140))], Fast);
        string job = await s.ChargingAsync(2, "C1", JobStatus.Dispatched);
        s.Store.Slow = to => to == JobStatus.InService;
        for (int i = 0; i < 3; i++) await s.Coordinator.ConfirmChargingStartedAsync(job, 0);
        check(s.Store.Log.Count == 0 && s.Store.Get(job)!.Status == JobStatus.Dispatched, "到桩确认还在写库，又确认了 2 次：没写成以前不记充电开始：" + string.Join("，", s.Store.Log));
        await s.Store.FinishAsync(ok: false);
        await s.Coordinator.WhenDoneAsync(job);
        await s.Coordinator.ConfirmChargingStartedAsync(job, 0);
        await s.Store.FinishAsync(ok: true);
        await s.Coordinator.WhenDoneAsync(job);
        check(s.Store.Log.Count == 1 && s.Store.Get(job)!.Status == JobStatus.InService, "那次没写进库、重新确认才写成：充电开始只记一次");
    }

    /// <summary>结束充电那次写库慢：每次评估都不再重复结束，不多记、不多算次数</summary>
    private static async Task SlowEndAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 140))], Fast);
        s.Telemetry.Report(2, 95, DateTime.UtcNow, 2);
        string job = await s.ChargingAsync(2, "C1");
        s.Store.Slow = to => to == JobStatus.Completed;
        await s.RunAsync(() => s.Store.IsSaving(job));
        await s.RunAsync(null, 500);
        check(s.Store.Log.Count == 0, "结束充电还在写库：没写成以前不记充电结束");
        await s.Store.FinishAsync(ok: false);   // 没写进库，再结束一次
        await s.RunAsync(null, 300);
        s.Store.Slow = null;
        await s.Store.FinishAsync(ok: true);
        await s.RunAsync(() => s.Store.Get(job)!.Status == JobStatus.Completed);
        await s.Coordinator.WhenDoneAsync(job);
        var notes = s.Coordinator.ReportsSnapshot().SelectMany(r => r.Notes).Where(n => n.Contains("充电结束")).ToList();
        check(s.Store.Log.SequenceEqual(["充完 " + job]) && notes.All(n => n.Contains("已充 1 次")), $"结束充电写库慢、中间还失败过一次：只记一次、次数只加 1：{string.Join("，", s.Store.Log)}；{notes.LastOrDefault()}");
    }

    /// <summary>每次写作业库都要 0.4 秒：低电量的车照样一次就去充电，挡着起点的空闲车一次就让开，不是建了作业又作废</summary>
    private static async Task SlowEveryWriteAsync(Action<bool, string> check)
    {
        await using (var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 180))], Fast))
        {
            s.Store.DelayMs = 400;
            s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
            s.Telemetry.Report(2, 25, DateTime.UtcNow, 2);
            await s.RunAsync(() => s.Store.All().Any(j => j is { Kind: IntentKind.Charging, ClaimedBy: 2, Status: JobStatus.Dispatched }));
            var all = s.Store.All().Where(j => j.Kind == IntentKind.Charging && j.JobId.Contains("2-")).ToList();
            check(all.Count == 1, $"每次写库 0.4 秒：低电量的车一次就去充电，没有作废重来（建了 {all.Count} 个充电作业：{string.Join("，", all.Select(j => $"{j.JobId} {j.Status}"))}）");
        }
        await using (var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 180))], Fast))
        {
            s.Store.DelayMs = 400;
            s.Telemetry.Report(1, 25, DateTime.UtcNow, 2);   // 1 号车低电量，接不了单，自己去充
            s.Telemetry.Report(2, 90, DateTime.UtcNow, 2);
            await s.Store.Inner.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, World.Cell(1, 60)), Dropoff = new PoseGoal(1, World.Cell(1, 80)), OrderTimeUtc = DateTime.UtcNow });
            await s.RunAsync(() => s.Store.Get("A") is { Status: JobStatus.Dispatched });
            check(s.Store.Get("A") is { ClaimedBy: 2, ClaimVersion: 1 }, "每次写库 0.4 秒：搬运单一次就派出");
        }
    }

    /// <summary>一张单的认领一直写不完：派车锁没有被它占着，每拍照跑、别的事照办；写成后马上接着提交</summary>
    private static async Task StuckClaimAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 180))], Fast);
        s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
        s.Telemetry.Report(2, 90, DateTime.UtcNow, 2);
        s.Store.Slow = to => to == JobStatus.Claimed;
        await s.Store.Inner.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, World.Cell(1, 60)), Dropoff = new PoseGoal(1, World.Cell(1, 80)), OrderTimeUtc = DateTime.UtcNow });
        await s.RunAsync(() => s.Store.IsSaving("A"));
        s.Store.Slow = null;
        int car = s.Store.Get("A")!.ClaimedBy!.Value, other = 3 - car;
        s.Telemetry.Report(other, 25, DateTime.UtcNow, 3);   // 另一台这时没电了
        await s.RunAsync(() => s.Store.All().Any(j => j is { Kind: IntentKind.Charging, Status: JobStatus.Dispatched } && j.ClaimedBy == other));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await s.Coordinator.HoldForManualAsync("没有这张单", 0, "测试");
        double ms = sw.Elapsed.TotalMilliseconds;
        check(s.Store.Get("A") is { Status: JobStatus.Claimed } a && a.ClaimedBy == car && ms < 150, $"一台车的认领一直写不完：单子先占着，另一台车照样去充电，别的事拿锁只等了 {ms:F0} 毫秒");
        await s.Store.FinishAsync(ok: true);
        await s.Coordinator.WhenDoneAsync("A");   // 没有再跑一拍
        check(s.Store.Get("A") is { Status: JobStatus.Dispatched, ClaimVersion: 1 }, $"认领写成了：不等下一拍，马上提交行走（{s.Store.Get("A")!.Status}）");
    }

    /// <summary>已经够电的车刚到桩、还没确认开始充：先不结束，不然只有结束没有开始</summary>
    private static async Task EndBeforeConfirmAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 140))], Fast);
        s.Telemetry.Report(2, 95, DateTime.UtcNow, 2);
        string job = await s.ChargingAsync(2, "C1", JobStatus.Dispatched);
        await s.RunAsync(null, 400);
        check(s.Store.Get(job)!.Status != JobStatus.Completed, "到桩还没确认，不结束充电：" + s.Store.Get(job)!.Status);
    }

    /// <summary>闲充的车被新单叫走：旧认领一时关不掉，车照样马上去干活，之后每拍接着关到关掉为止</summary>
    private static async Task KeepClosingAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 140))], Fast);
        s.Telemetry.Report(1, 25, DateTime.UtcNow, 2);   // 1 号车低电量，接不了单
        s.Telemetry.Report(2, 65, DateTime.UtcNow, 2);
        string job = await s.ChargingAsync(2, "C1");
        s.Hold = 5;   // 前 5 次都关不掉
        await s.Store.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, World.Cell(1, 60)), Dropoff = new PoseGoal(1, World.Cell(1, 80)), OrderTimeUtc = DateTime.UtcNow });
        await s.RunAsync(() => s.Store.Get("A") is { ClaimedBy: 2, Status: JobStatus.Dispatched });
        await s.RunAsync(null, 500);
        check(s.Hold == 0 && s.Store.Get(job)!.Status == JobStatus.Cancelled && s.Store.Log.SequenceEqual(["打断 " + job]), $"充电中被叫走，认领一时关不掉：车马上去干活，认领接着关到关掉为止（还差 {s.Hold} 次），充电结束只记一次：{string.Join("，", s.Store.Log)}");
    }

    /// <summary>起点、终点不在同一层的单：载货车不能乘提升机，不派车，马上提示改终点；改终点也不许选别的层；改到同一层以后照常派</summary>
    private static async Task CrossLayerAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([], Fast);
        await s.Store.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, World.Cell(1, 60)), Dropoff = new PoseGoal(2, World.Cell(2, 80)), OrderTimeUtc = DateTime.UtcNow });
        s.Coordinator.SetPlanned(new Dictionary<int, PlannedCargo>(), new Dictionary<int, PlannedCargo>());
        await s.RunAsync(() => s.Coordinator.WaitsSnapshot().ContainsKey("A"));
        await s.RunAsync(null, 400);
        check(s.Coordinator.WaitsSnapshot()["A"] is { Code: TaskWait.NoRoute } && s.Store.Get("A")!.Status == JobStatus.New, "跨层的搬运单：不派车，提示没有路、请改终点");
        await s.Coordinator.ChangeDropoffAsync("A", new PoseGoal(1, World.Cell(1, 80)), 0);
        await s.RunAsync(() => s.Store.Get("A") is { Status: JobStatus.Dispatched });
        check(true, "终点改到同一层以后：照常派车");
    }

    /// <summary>停在桩上的车原地充电：日志里看得到</summary>
    private static async Task InPlaceLogAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 140))], Fast);
        s.Telemetry.Report(1, 90, DateTime.UtcNow, 2);
        s.Telemetry.Report(2, 50, DateTime.UtcNow, 2);
        await s.RunAsync(() => s.Store.All().Any(j => j is { Kind: IntentKind.Charging, ClaimedBy: 2, Status: JobStatus.InService }));
        check(s.Coordinator.AlarmsSnapshot().Count(a => a.Contains("车2") && a.Contains("原地充电")) == 1, "停在桩上原地充电：写一条日志");
    }

    /// <summary>空闲车停在起点上、没报过电量：不知道还剩多少电，不叫它让</summary>
    private static async Task UnknownSocAsync(Action<bool, string> check)
    {
        await using var s = await Rig.CreateAsync([new("C1", 1, World.Cell(1, 110))], Fast, known: [1]);
        await s.Store.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, World.Cell(1, 140)), Dropoff = new PoseGoal(1, World.Cell(1, 80)), OrderTimeUtc = DateTime.UtcNow });
        string? Told() => s.Coordinator.AlarmsSnapshot().FirstOrDefault(a => a.Contains("A 的起点被它占住"));
        await s.RunAsync(() => Told() is not null);
        check(Told()!.Contains("开不动"), "占着起点的空闲车电量未知：当成不能叫它动：" + Told());
    }

    /// <summary>真实内核 + 写库可以卡住、认领可以关不掉的派车执行器；车和地图同 Site（1、2 号车在第 1 层 100、140 格）</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private Site _site = null!;
        public DispatchCoordinator Coordinator = null!;
        public readonly SlowStore Store = new();
        public readonly TelemetryStore Telemetry = new();
        public int Hold;   // 接下来几次关认领都报还没关掉
        public TimeSpan Ahead;   // 执行器的时钟往前拨多少
        public readonly List<(int? Rms, string Text)> Checks = [];   // 写进报警记录的

        public static async Task<Rig> CreateAsync(ChargerConfig[] chargers, ChargingConfig charging, int[]? reserved = null, int[]? known = null, int debounce = 60, Action<AssignmentResult>? computed = null, Func<MoveRequest, SubmitOutcome?>? refuse = null, LayerConfig? layer = null)
        {
            var s = new Rig { _site = await Site.CreateAsync(cap: null, chargers: chargers) };
            var map = s._site.Builder.Map;
            var cfg = StrategyConfig.Default(map.ConfigVersion) with { Charging = charging, Layer = layer ?? new LayerConfig(AllowChangeLayer: true, ReservedLayers: reserved, DebounceSeconds: debounce) };
            foreach (int id in known ?? [1, 2, 3]) s.Telemetry.Report(id, 80, DateTime.UtcNow, 1);
            var builder = new StrategySnapshotBuilder("s", s._site.Runtime, map, () => cfg, s.Store, s.Telemetry, [], chargers, () => DateTime.UtcNow + s.Ahead);
            var gateway = CloseHook.Wrap(new KernelMoveGateway(s._site.Runtime), () => s.Hold > 0 && s.Hold-- > 0);
            if (refuse is not null) gateway = RefuseHook.Wrap(gateway, refuse);
            s.Coordinator = new DispatchCoordinator("s", cfg, map, new Dictionary<string, IVehicleAdapter> { ["m"] = new FourWayModelAdapter("m") }, s.Store, gateway, builder,
                new Watched(new StrictOrderDispatchPolicy(cfg), computed), new DefaultChargingPolicy(cfg), () => DateTime.UtcNow + s.Ahead) { OnManualCheck = (rms, text) => { s.Checks.Add((rms, text)); return Task.CompletedTask; } };
            return s;
        }

        /// <summary>照常算，算完、提交之前先做 computed</summary>
        private sealed class Watched(IDispatchPolicy inner, Action<AssignmentResult>? computed) : IDispatchPolicy
        {
            public AssignmentResult Assign(StrategySnapshot snap, ITrialPlanner planner, DispatchBudget budget) { var r = inner.Assign(snap, planner, budget); computed?.Invoke(r); return r; }
        }

        public Task StopChargerAsync(int cell) => _site.Runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.ChargingPoint(cell), "坏桩"));
        public async Task EnableAsync(int rms, int cell) { await _site.Runtime.ManualAsync(new ManualCommand.ExitMaintenance(rms)); _site.Vehicles.Report(rms, _site.Builder.Map.LayerOf(cell), cell); }
        public Task DisableAsync(int rms) => _site.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(rms, "停用", "测试"));

        /// <summary>这台车停在桩上，手上有充电作业 CHG-车号-0-1，缺省 = 正在充</summary>
        public async Task<string> ChargingAsync(int rms, string charger, JobStatus status = JobStatus.InService)
        {
            var ks = await _site.Runtime.QueryAsync();
            var at = new PoseGoal(1, ks.Vehicles.Single(v => v.RmsId == rms).LastConfirmed.CellIdx);
            string id = $"CHG-{rms}-0-1";
            Store.Inner.Restore(JobRecord.Rehydrate(new JobRecord { JobId = id, Kind = IntentKind.Charging, Pickup = at, Dropoff = at, ChargerCode = charger, OrderTimeUtc = DateTime.UtcNow },
                status, 4, 1, 1, rms, $"s:{id}:S1:C1", ks.NowTick, null, null, null));
            return id;
        }

        /// <summary>跑到 done；done 为空就跑 ms 毫秒</summary>
        public async Task RunAsync(Func<bool>? done, int ms = 15000)
        {
            for (var limit = DateTime.UtcNow.AddMilliseconds(ms); done?.Invoke() != true; await Task.Delay(20))
            {
                if (DateTime.UtcNow > limit) { if (done is null) return; throw new InvalidOperationException("未通过 没有等到结果：" + string.Join(" / ", Store.All().Select(j => $"{j.JobId} {j.Status} 车{j.ClaimedBy}")) + "；" + string.Join(" / ", Coordinator.AlarmsSnapshot())); }
                await _site.Runtime.PumpAsync();
                await Coordinator.TickAsync((await _site.Runtime.QueryAsync()).NowTick);
            }
        }

        public ValueTask DisposeAsync() => _site.DisposeAsync();
    }

    /// <summary>写库会卡住的作业库：Slow 选中的那次改动先没有结果，等 FinishAsync 才写成或没写成；另记下充电的开始和结束</summary>
    private sealed class SlowStore : IJobStore
    {
        public readonly InMemoryJobStore Inner = new("s");
        public readonly List<string> Log = [];
        public Func<JobStatus, bool>? Slow;
        public int DelayMs;   // 每次写都要这么久
        public bool LoseClaims;   // 认领过一会儿才知道没写进库
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Func<Task<bool>> Write, TaskCompletionSource<bool> Done)> _slow = [];

        private Task<bool> WriteAsync(string id, JobStatus to, Func<Task<bool>> write)
        {
            if (_slow.ContainsKey(id)) return Task.FromResult(false);
            if (Slow?.Invoke(to) != true && DelayMs == 0) return write();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _slow[id] = (write, done);
            if (DelayMs > 0) _ = Task.Delay(DelayMs).ContinueWith(async _ => { _slow.Remove(id, out var _); done.SetResult(await write()); }, TaskScheduler.Default);
            return done.Task;
        }
        public async Task FinishAsync(bool ok)
        {
            var left = _slow.Values.ToList();
            _slow.Clear();
            foreach (var x in left) x.Done.SetResult(ok && await x.Write());
        }
        public bool IsSaving(string jobId) => _slow.ContainsKey(jobId);
        public Task WhenSavedAsync(string jobId) => _slow.TryGetValue(jobId, out var x) ? x.Done.Task : Task.CompletedTask;
        public Task AddAsync(JobRecord job) => DelayMs == 0 ? Inner.AddAsync(job) : WriteAsync(job.JobId, JobStatus.New, async () => { await Inner.AddAsync(job); return true; });
        public IReadOnlyList<JobRecord> All() => Inner.All();
        public JobRecord? Get(string jobId) => Inner.Get(jobId);
        public async Task<ClaimResult> TryClaimAsync(string jobId, long expectedVersion, int rmsId, int nowTick)
        {
            if (LoseClaims) { await Task.Delay(5); return new ClaimResult(false, "没写进库：测试"); }
            var claim = await Inner.TryClaimAsync(jobId, expectedVersion, rmsId, nowTick);   // 同正式的库：马上对外算被占，写完才有结果
            if (claim.Success) await WriteAsync(jobId, JobStatus.Claimed, () => Task.FromResult(true));
            return claim;
        }
        public Task<bool> TransitionAsync(string jobId, long claimVersion, JobStatus from, JobStatus to, int nowTick, Action<JobRecord>? mutate = null) =>
            WriteAsync(jobId, to, () => Inner.TransitionAsync(jobId, claimVersion, from, to, nowTick, mutate));
        public Task<bool> ReleaseToPoolAsync(string jobId, long claimVersion, int nowTick, string reason) => WriteAsync(jobId, JobStatus.Cancelled, () => Inner.ReleaseToPoolAsync(jobId, claimVersion, nowTick, reason));
        public Task<bool> CompleteAsync(string jobId, long claimVersion, int nowTick) => WriteAsync(jobId, JobStatus.Completed, () => Inner.CompleteAsync(jobId, claimVersion, nowTick));
        public Task AppendOutboxAsync(OutboxEvent e) => Inner.AppendOutboxAsync(e);
        public Task AddEvasionStatsAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => Inner.AddEvasionStatsAsync(day, rows);
        public Task SetEvasionAdviceAsync(DateTime day, IReadOnlyList<SegmentDay> rows) => Inner.SetEvasionAdviceAsync(day, rows);
        public Task<IReadOnlyList<SegmentDay>> LoadEvasionStatsAsync(DateTime since) => Inner.LoadEvasionStatsAsync(since);
        public Task ChargeStartedAsync(JobRecord job, double? soc) { Log.Add("开始 " + job.JobId); return Task.CompletedTask; }
        public Task ChargeEndedAsync(string jobId, double? soc, bool finished) { Log.Add($"{(finished ? "充完" : "打断")} {jobId}"); return Task.CompletedTask; }
    }
}

/// <summary>关认领时可以报“还没关掉”</summary>
public class CloseHook : DispatchProxy
{
    private IMoveGateway _inner = null!;
    private Func<bool> _hold = null!;
    public static IMoveGateway Wrap(IMoveGateway inner, Func<bool> hold)
    {
        var p = Create<IMoveGateway, CloseHook>();
        (((CloseHook)(object)p)._inner, ((CloseHook)(object)p)._hold) = (inner, hold);
        return p;
    }
    protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name == nameof(IMoveGateway.CloseClaimAsync) && _hold() ? Task.FromResult(ClaimCloseState.Closing) : m.Invoke(_inner, a);
}

static partial class EvasionTests
{
    /// <summary>认领关闭要写进库才算数（同正式库，不是当场写完）：低电量换桩、被新单叫走，都要一次做成，不能刚放开又在原地接着充</summary>
    public static async Task ChargeLeaveAsync(Action<bool, string> check)
    {
        static IKernelStore Db()
        {
            KernelTests.FlakyStore.Create(out var db).Fault = (name, _) => name == nameof(IKernelStore.SaveClaimFenceAsync) ? Task.Delay(1) : null;
            return db;
        }
        await using (var s = await Site.CreateAsync(Storage, charger: Charger, store: Db()))
        {
            await s.AddAsync(1, At(2, 4));
            await s.AddAsync(2, Charger);
            (s.Soc[1], s.Soc[2]) = (50, 50);
            var (store, co) = s.StartDispatch(new ChargingConfig(Enabled: true));
            await s.RunAsync(() => store.All().Any(j => j.ClaimedBy == 2 && j.Status == JobStatus.InService), 100);
            await s.RunAsync(() => false, 70);   // 充了一阵，过了冷却时间
            s.Soc[1] = 15;
            bool ok = await s.RunAsync(() => s.Cell(1) == Charger && s.Cell(2) != Charger, 120);
            check(ok && store.All().Count(j => j is { Kind: IntentKind.Charging, Pickup: var at } && j.JobId.StartsWith("CHG-2-")) == 1, $"低电量换桩：桩上的车一次就让出来，没有在原地又充起来（车1 在 {s.Cell(1)}，车2 在 {s.Cell(2)}）：" + string.Join("；", store.All().Select(j => $"{j.JobId} {j.Status}")));
        }
        await using (var s = await Site.CreateAsync([Down[0][4]], charger: Charger, store: Db()))
        {
            await s.AddAsync(2, Charger);
            s.Soc[2] = 65;
            var (store, _) = s.StartDispatch(new ChargingConfig(Enabled: true));
            await s.RunAsync(() => store.All().Any(j => j.ClaimedBy == 2 && j.Status == JobStatus.InService), 100);
            await s.RunAsync(() => false, 70);
            await s.JobAsync("J1", Down[0][4], Line[1]);
            int ticks = 0;
            await s.RunAsync(() => ++ticks > 0 && store.Get("J1")!.ClaimedBy == 2, 30);
            check(store.Get("J1")!.ClaimedBy == 2 && ticks <= 5 && store.All().Count(j => j.Kind == IntentKind.Charging) == 1, $"闲充的车来了新单：马上叫走，没有又充起来再叫一次（{ticks} 拍，充电作业 {store.All().Count(j => j.Kind == IntentKind.Charging)} 个）");
        }
    }
}
