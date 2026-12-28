using Kean.Domain;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Vehicles.Galaxis;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using Kean.Infrastructure.Connection.Kernel.Galaxis;
using Types = Kean.Domain.Device.Vehicles.Galaxis.GalaxisCodec.TaskTypes;

/// <summary>取货全流程：真实内核、车辆网关、Galaxis 编解码、派车执行器、业务桥接；车是假的，校验规则同仿真器（下发载荷、托板和实际载货不一致就回 3）。</summary>
static partial class PickupTests
{
    private const int W = 12, H = 8, Start = 1 * W + 8, End = 3 * W + 8, Empty = 5 * W + 8, Other = 6 * W + 3, Far = 3 * W + 2;   // Far：送过去要拐弯，送货分两段

    public static async Task RunAsync(Action<bool, string> check)
    {
        await using (var s = new Site())
        {
            GalaxisCodec.Status Beat(int pallet, int rack) => s.Car.Status() with { PalletStatus = pallet, HasRack = rack };
            check(s.Codec.Normalize(Beat(0, 0)).Load == LoadState.Empty, "心跳：托板在低位、上方有货 = 空车停在货下");
            check(s.Codec.Normalize(Beat(1, 0)).Load == LoadState.Loaded && s.Codec.Normalize(Beat(1, 1)).Load is null, "心跳：托板在上位且上方有货才报载货；上位没检测到货时说不清，不当空车");
            check(s.Codec.Normalize(Beat(2, 0)).Load is null, "心跳：托板异常时载货说不清");

            await s.StartAsync();
            bool still = await s.MovingAsync(s.Car.Status()), manual = await s.MovingAsync(s.Car.Status() with { CarStatus = 6 }), driving = await s.MovingAsync(s.Car.Status() with { CarStatus = 2, DriveDirection = 1 });
            check(!still && manual && driving, "遥控开着、正在走的车算在动，停着的不算");
            await s.MovingAsync(s.Car.Status());
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Done.IndexOf(Types.Lift) is >= 0 and var up && s.Car.Done.LastIndexOf(Types.Lower) > up && s.Car.Rejected == 0, "起点有货：先顶升再带货走，车没有回 3");
            check(s.Car.Goods.SetEquals([End]) && s.Table.Picked.SequenceEqual([1L]), "起点有货：货送到终点，起点取货回写一次");
        }
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Table.Add(1, Empty, End);
            await s.RunUntilAsync(() => s.Table.Remark(1)?.Contains("pickup.no_goods") == true);
            await s.RunAsync(60);
            check(s.Job is { Status: JobStatus.ManualRequired, ClaimedBy: 1 } && s.Car.Raised && s.Car.Cell == Empty && !s.Car.Done.Contains(Types.Lower) && s.Car.Rejected == 0, "起点没货：车和托板保持原样，不放下、不解绑、不出发");
            check(s.Table.Picked.Count == 0 && s.GoodsChanged.Count == 0, "起点没货：不清起点货位");
            check(!s.Runtime.QueryAsync().Result.Alarms.Any(a => a.Kind == AlarmKind.ManualCheckRequired), "起点没货：只在任务上提示，不报警");
            check(await s.ResendAsync(true) is { Done: false } r && r.Message.Contains("报无货"), "起点没货：开关报无货，不能重发");
            check(await s.StepAsync(KernelManualAction.UnbindJob) is { Done: false }, "起点没货：托板没放下，不能解绑");
            s.Car.SetCargo(false);   // 人用遥控放下托板
            await s.RunAsync(5);
            check((await s.StepAsync(KernelManualAction.UnbindJob)).Done, "起点没货：人放下托板后可以解绑");
            await s.RunUntilAsync(() => s.Table.Rms(1) == 0);
            check(true, "起点没货：解绑后业务行清掉车号，人工可以完成指令组");

            s.Car.Goods.Add(Start);
            s.Table.Add(3, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(3));
            check(s.Car.Rejected == 0, "起点没货：同一台车接着做下一单");
            s.Table.Set(1, r => r with { Status = 901 });   // 人工完成
            await s.RunUntilAsync(() => s.Job!.Status == JobStatus.Cancelled && !s.Table.Has(1));
            check(true, "起点没货：业务取消后作业作废、业务行删除");
        }
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Coordinator.DispatchPaused = true;
            s.Table.Add(4, Start, End);
            await s.RunUntilAsync(() => s.Store.Get("RMS-4-4") is not null && s.Table.Job(4) is not null);
            s.Table.Set(4, r => r with { Level = 7 });
            await s.RunUntilAsync(() => s.Store.Get("RMS-4-4")!.Priority == 7);
            check(s.Store.Get("RMS-4-4")!.Status == JobStatus.New, "排队中的作业：业务改优先级后按新的排");
            s.Table.Set(4, r => r with { Status = 900 });
            await s.RunUntilAsync(() => !s.Table.Has(4));
            check(s.Store.Get("RMS-4-4")!.Status == JobStatus.Cancelled && s.Car.Done.Count == 0, "排队中的作业：取消后不再派车");
            s.Table.Add(5, Start, End, status: 900);
            await s.RunUntilAsync(() => !s.Table.Has(5));
            check(s.Store.Get("RMS-5-5") is null, "还没入池就取消：不建作业，直接删行");
        }
        await using (var s = new Site())
        {
            await s.StartAsync();
            await s.IdleAsync();
            await s.RunAsync(10);   // 先从轨道上让开
            await s.IdleAsync();
            int at = s.Car.Cell;
            check((await s.ServiceByHandAsync(MoveKind.PickUp, true)).Empty, "人工原地空顶");
            s.Table.Add(9, Start, End);
            await s.RunAsync(20);
            check(s.Store.Get("RMS-9-9") is { Status: JobStatus.New } && s.Car.Rejected == 0 && s.Coordinator.AlarmsSnapshot().Any(a => a.Contains("托板在上位")), "托板升着没放下：不派新单，报警提示人");
            s.Table.Set(9, r => r with { Status = 900 });
            check((await s.ServiceByHandAsync(MoveKind.DropOff, true)).Ok, "人工放下托板");
            await s.RunUntilAsync(() => !s.Table.Has(9));
            s.Car.Goods.UnionWith([at, Start]);
            s.Car.Hold = t => t == Types.Lift;
            var lift = s.ServiceByHandAsync(MoveKind.PickUp);
            await s.RunUntilAsync(() => s.Car.Holding);
            s.Table.Add(1, Start, End);
            check(!(await s.ServiceByHandAsync(MoveKind.PickUp)).Ok, "人工原地取货还没做完：再点一次被拒");
            await s.RunAsync(20);
            check(s.Job is { Status: JobStatus.New, ClaimedBy: null }, "人工原地取货还没做完：不给这台车派新单");
            s.Car.Hold = null;
            await s.RunUntilAsync(() => lift.IsCompleted);
            await s.RunAsync(20);
            check((await lift).Ok && s.Job is { Status: JobStatus.New, ClaimedBy: null } && s.Car.Cell == at, "人工原地取到货以后：车上有货，仍不派新单");
            check((await s.ServiceByHandAsync(MoveKind.DropOff, true)).Ok, "人工原地放货");
            await s.Runtime.SetGoodsStateAsync(at, true);   // 人工命令放完货会登记该格有货
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([at, End]) && s.Car.Rejected == 0, "人工放下以后：车照常接单");
        }
        await StepTestsAsync(check);
        await CrashAfterFinishAsync(check);
        await StaleClaimsAsync(check);
    }

    /// <summary>
    /// 一台车搬一托货来回倒，同时随机出错：作业库、业务表、内核存储写不进，写成了但回复丢了，指令记录读不出来；随机取消、重启后端。
    /// 出错停下来以后，每张单都要自己收尾，货只有一托、在该在的地方，车没有收到做不了的指令
    /// </summary>
    public static Task FaultsAsync(Action<bool, string> check, int from, int count, double rate) => RunCasesAsync([.. Enumerable.Range(from, count).Select(seed => (Func<Task>)(async () =>
    {
        var rnd = new Random(seed);
        var log = new List<string>();
        var f = new Faults(seed);
        try
        {
            await using var s = new Site(faults: f);
            await s.StartAsync();
            await s.RunAsync(5);
            int[] slots = [Start, End, Empty, Far];
            int at = Start;
            s.Car.Goods.Add(at);
            await s.Runtime.SetInitialGoodsStateAsync([at]);
            for (int n = 1; n <= 5; n++)
            {
                int to = slots.Where(x => x != at).ElementAt(rnd.Next(3)), cancelAt = rnd.Next(3) == 0 ? rnd.Next(4, 40) : -1, restartAt = rnd.Next(3) == 0 ? rnd.Next(4, 60) : -1, calmAt = rnd.Next(20, 80);
                bool byHand = rnd.Next(2) == 0, wanted = false, restarted = false;
                string id = $"RMS-{n}-{n}";
                log.Add($"{n}：{at}→{to} 取消@{cancelAt}{(byHand ? "手" : "WMS")} 重启@{restartAt} 平静@{calmAt}");
                f.Rate = rate;
                s.Table.Add(n, at, to);
                for (int step = 0; step < calmAt && s.Table.Has(n); step++)
                {
                    await s.RunAsync(1);
                    if (step == restartAt) { f.Rate = 0; await s.RestartAsync(); f.Rate = rate; restarted = true; }
                    if (step != cancelAt || s.Store.Get(id) is not { Segment: 1 } || !s.Table.Has(n)) continue;
                    wanted = true;
                    if (!byHand) s.Table.Set(n, r => r with { Status = 900 });
                    else
                    {
                        var cancel = s.CancelByHandAsync(id);   // 和执行器、桥接同时跑
                        await s.RunAsync(1);
                        try { log.Add("  手工取消 " + await cancel); } catch (TimeoutException) { }
                    }
                }
                f.Rate = 0;
                await s.RunUntilAsync(() => !s.Table.Has(n) && s.Store.Get(id) is not { Status: not (JobStatus.Completed or JobStatus.Cancelled) } || (wanted || restarted) && s.Store.Get(id) is { Status: JobStatus.ManualRequired });
                if (s.Store.Get(id) is { Status: JobStatus.ManualRequired }) break;   // 取到货以后才取消，或指令刚记下还没发出去就重启：按规则等人，货不会丢
                await s.IdleAsync();
                bool done = s.Table.Done.Contains(n);
                if (!done && !wanted) throw new InvalidOperationException($"{id} 没人取消却没了");
                if (done) at = to;
                if (!s.Car.Goods.SetEquals([at]) || s.Car.Raised) throw new InvalidOperationException($"{id} 做完，货应在 {at}，实际在 {string.Join(",", s.Car.Goods)}，托板{(s.Car.Raised ? "升着" : "放下")}");
                if (s.Car.Rejected > 0) throw new InvalidOperationException($"{id} 车收到做不了的指令");
            }
        }
        catch (Exception ex) { throw new InvalidOperationException($"随机故障 种子 {seed}：{ex.Message}\n    {string.Join("\n    ", log)}"); }
        check(true, $"随机故障 种子 {seed}：出错 {f.Count} 次，每张单都自己收尾，没有重复派、丢单、锁死");
    }))]);

    /// <summary>按概率出错：一半在写之前，一半在写成之后（回复丢了）</summary>
    private sealed class Faults(int seed)
    {
        private readonly Random _rnd = new(seed * 7919);
        public double Rate; public int Count;
        public void Hit() { lock (_rnd) if (_rnd.NextDouble() < Rate / 2) { Count++; throw new TimeoutException("测试：库超时"); } }
    }

    /// <summary>内核自己的存储（车辆、路线、认领关闭记录），每次读写都可能出错</summary>
    public class FlakyKernelStore : System.Reflection.DispatchProxy
    {
        private IKernelStore _inner = null!; private Action _hit = null!;
        public static IKernelStore Of(IKernelStore inner, Action hit)
        {
            var p = Create<IKernelStore, FlakyKernelStore>();
            (((FlakyKernelStore)(object)p)._inner, ((FlakyKernelStore)(object)p)._hit) = (inner, hit);
            return p;
        }
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
        {
            if (!typeof(Task).IsAssignableFrom(m!.ReturnType)) return m.Invoke(_inner, args);
            try { _hit(); var r = m.Invoke(_inner, args); _hit(); return r; }
            catch (TimeoutException ex)
            {
                if (m.ReturnType == typeof(Task)) return Task.FromException(ex);
                return typeof(Task).GetMethods().Single(x => x is { Name: nameof(Task.FromException), IsGenericMethod: true }).MakeGenericMethod(m.ReturnType.GetGenericArguments()[0]).Invoke(null, [ex]);
            }
        }
    }

    /// <summary>作业表，每次读写都可能出错；重启后数据还在</summary>
    private sealed class JobTable(Faults faults) : IBackgroundWorkUnit<IKernelJobRepository>
    {
        private readonly Dictionary<string, KernelJobModel> _rows = [];
        private readonly SemaphoreSlim _one = new(1, 1);
        private IKernelJobRepository? _repo;
        public Func<string, bool> HasOrder = _ => false;   // 业务行还在
        public Func<Task>? Before;   // 每次读写之前：卡住、变慢，或直接报错
        private IKernelJobRepository Repo => _repo ??= Fake.Of<IKernelJobRepository>((name, a) =>
        {
            switch (name)
            {
                case nameof(IKernelJobRepository.GetActiveJobsAsync): return _rows.Values.Where(r => r.status is not ("Completed" or "Cancelled") || r.status == "Cancelled" && HasOrder(r.job_id)).ToList();
                case nameof(IKernelJobRepository.GetJobForUpdateAsync): return _rows.GetValueOrDefault((string)a[1]!);
                case nameof(IKernelJobRepository.InsertJobAsync) or nameof(IKernelJobRepository.OverwriteFinishedJobAsync): _rows[((KernelJobModel)a[0]!).job_id] = (KernelJobModel)a[0]!; return null;
                case nameof(IKernelJobRepository.TryUpdateJobVersionAsync):
                    var row = (KernelJobModel)a[0]!;
                    if (_rows[row.job_id].job_version != (long)a[1]!) return false;
                    _rows[row.job_id] = row;
                    return true;
                default: return null;
            }
        });
        public async Task<T> Execute<T>(Func<IKernelJobRepository, Task<T>> work, bool replayable = false, CancellationToken ct = default)
        {
            await _one.WaitAsync(ct);
            try { if (Before is { } b) await b(); faults.Hit(); var r = await work(Repo); faults.Hit(); return r; }
            finally { _one.Release(); }
        }
        public Task Execute(Func<IKernelJobRepository, Task> work, bool replayable = false, CancellationToken ct = default) => Execute(async r => { await work(r); return 0; }, replayable, ct);
        public T ExecuteSync<T>(Func<IKernelJobRepository, Task<T>> work, bool replayable = false) => Execute(work).GetAwaiter().GetResult();
        public void ExecuteSync(Func<IKernelJobRepository, Task> work, bool replayable = false) => Execute(work).GetAwaiter().GetResult();
    }

    /// <summary>行走指令丢了、作废确认晚到：放行了的路要接着走完</summary>
    public static Task WalkAsync(Action<bool, string> check) => RunCasesAsync(
    [
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Car.LoseLoaded = 3;   // 首发和前两次重发都没送到
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            bool reset = (await s.Runtime.QueryAsync()).Alarms.Any(a => a.Message.Contains("作废全部命令"));
            check(s.Table.Done.Contains(1) && s.Car.Goods.SetEquals([End]) && !reset, $"送货途中指令丢了 3 次，还在重发：不当成空闲、不取消路线，第 4 次送到后接着送（{s.Job?.Status}，{(reset ? "被取消过" : "没被取消")}）");
        },
        // 走过的点没扫到码：报到后面的格时，中间的逐格补上，占格才能一格格让出来
        async () =>
        {
            await using var g = await GatewayRig.StartAsync(2, 3, new GrantAll(""));
            var seen = new List<int>();
            g.Gateway.PositionChanged += e => { lock (seen) if (e.RouteId == "A") seen.Add(e.Pose.CellIdx % W); };
            await g.Gateway.DispatchRouteAsync(1, g.Way("A", (2, 3), (3, 3), (4, 3), (5, 3), (6, 3)));   // 假车一下走到这段的终点，中间三格都没报
            await g.UntilAsync(() => g.Has("A Completed"));
            lock (seen) check(seen.SequenceEqual([3, 4, 5, 6]), $"走过的点没扫到码：中间的格补上（{string.Join(",", seen)}）");
        },
        // 一格一格走，路上有的格漏扫：漏的那一刻不知道，扫到后面的格时一起补上；停下的格漏扫，报完成时补上
        async () =>
        {
            foreach (var (what, blank) in new (string, int[])[] { ("漏 1 格", [4]), ("连漏 3 格", [4, 5, 6]), ("漏停下的那格", [8]), ("路上和停下的都漏", [5, 7, 8]) })
            {
                await using var g = await GatewayRig.StartAsync(2, 3, new GrantAll(""));
                g.Car.Walk = true;
                g.Car.Blank.UnionWith(blank.Select(x => 3 * W + x));
                var seen = new List<(int Cell, int Car)>();
                g.Gateway.PositionChanged += e => { lock (seen) if (e.RouteId == "A") seen.Add((e.Pose.CellIdx % W, g.Car.Cell % W)); };
                await g.Gateway.DispatchRouteAsync(1, g.Way("A", (2, 3), (3, 3), (4, 3), (5, 3), (6, 3), (7, 3), (8, 3)));
                await g.UntilAsync(() => g.Has("A Completed"));
                lock (seen) check(seen.Select(x => x.Cell).SequenceEqual([3, 4, 5, 6, 7, 8]) && blank.All(b => g.Logs.Any(l => l.Contains("漏扫") && l.Contains($"{3 * W + b}"))),
                    $"漏扫，{what}：逐格补上，记了日志（报的格@车当时在的格：{string.Join(" ", seen.Select(x => $"{x.Cell}@{x.Car}"))}）");
            }
        },
        // 同一格老是扫不到：提示检查这个码，只提示一次；偶尔漏一次的不提示
        async () =>
        {
            await using var g = await GatewayRig.StartAsync(2, 3, new GrantAll(""));
            g.Gateway.CodeOf = c => $"码{c % W}";
            g.Car.Walk = true;
            for (int i = 0; i < 7; i++)
            {
                g.Car.Blank.Clear();
                g.Car.Blank.Add(3 * W + 4);
                if (i == 3) g.Car.Blank.Add(3 * W + 6);
                var way = Enumerable.Range(2, 7).Select(x => (x, 3)).ToArray();
                await g.Gateway.DispatchRouteAsync(1, g.Way($"R{i}", i % 2 == 0 ? way : [.. way.Reverse()]));
                await g.UntilAsync(() => g.Has($"R{i} Completed"));
            }
            var told = g.Logs.Where(l => l.Contains("经常收不到格码")).ToList();
            check(told is [var one] && one.Contains("码4") && one.Contains("漏了 5 次"), $"同一格连着漏扫 5 次：提示检查二维码，只提示一次，偶尔漏一次的不提示（{string.Join(" / ", told)}）");
        },
        // 停下的取货点没扫到码，车报了完成：取完货接着送，不能当成“起点不符”一直停着
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Car.Unread = Start;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            check(s.Table.Done.Contains(1) && s.Car.Goods.SetEquals([End]), $"停下的点没扫到码、车报了完成：接着送（{s.Job?.Status}）");
        },
        // 送货路上有一格读成别处的格，车在这一格上报几帧就错几帧：不转故障、不报警，接着送到
        async () =>
        {
            foreach (int frames in new[] { 1, 2, 6 })
            {
                await using var s = new Site();
                await s.StartAsync();
                s.Car.Walk = true;
                s.Car.Dwell = frames;
                s.Car.Goods.Add(Start);
                s.Table.Add(1, Start, End);
                await s.RunUntilAsync(() => s.Job is { Segment: 2 });
                s.Car.Wrong[Start + W] = Other;   // 起点和终点中间那一格
                bool fault = false, unsure = false;
                await s.RunUntilAsync(() =>
                {
                    var v = s.Runtime.QueryAsync().Result.Vehicles[0];
                    (fault, unsure) = (fault | v.State == VehicleState.Fault, unsure | v.OffRouteCell == Other);
                    return s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired };
                });
                int bad = s.Runtime.QueryAsync().Result.Alarms.Count(a => a.Kind == AlarmKind.OutOfRange && a.Level != AlarmLevel.Info);
                check(unsure && !fault && bad == 0 && s.Table.Done.Contains(1) && s.Car.Goods.SetEquals([End]), $"送货路上误读，错码连着报 {frames} 帧：不转故障、不报警，接着送到（{s.Job?.Status}，报警 {bad} 条）");
            }
        },
        // 去取货的路上，车被人开到了路线外面：停稳后按它报的格登记，自动接着取、接着送
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Car.Hold = _ => true;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Car.Holding);
            s.Car.PowerCycle();
            s.Car.Hold = null;
            s.Car.PlaceEmpty(Far);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            int bad = s.Runtime.QueryAsync().Result.Alarms.Count(a => a.Kind == AlarmKind.OutOfRange && a.Level != AlarmLevel.Info);
            check(s.Table.Done.Contains(1) && s.Car.Goods.SetEquals([End]) && bad == 0, $"车停在路线外面：按它报的格登记，自动接着做完（{s.Job?.Status}，报警 {bad} 条）");
        },
        // 送货途中，指令状态写库出错几秒就好：接着送，不转故障、不取消路线
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            int left = 4;
            s.TaskWriteFails = t => t.Status != DeviceTaskStatus.Sent && s.Job?.Segment == 2 && left-- > 0;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            var bad = (await s.Runtime.QueryAsync()).Alarms.FirstOrDefault(a => a.Message.Contains("设备故障") || a.Message.Contains("作废全部命令"))?.Message;
            check(left <= 0 && s.Table.Done.Contains(1) && s.Car.Goods.SetEquals([End]) && bad is null, $"送货途中指令状态写库短暂出错：写好了接着送（{s.Job?.Status}，{bad ?? "没报故障、没取消"}）");
        },
        // 取货、放货指令写库报超时、其实写进去了：不能当成已经发过一直等
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            int late = 0;
            s.TaskWriteLate = t => t.Kind is DeviceTaskKind.PickUp or DeviceTaskKind.DropOff && t.Status == DeviceTaskStatus.Sent && late++ % 2 == 0;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            check(late == 4 && s.Table.Done.Contains(1) && s.Car.Goods.SetEquals([End]) && s.Car.Done.Count(x => x == Types.Lift) == 1, $"取放货指令写库报超时、其实写进了：按原任务号重写再发，只做一次（{s.Job?.Status}，写了 {late} 次）");
        },
        // 指令台账写库一直不返回（那几行被锁住 20 秒）：没写成的指令不发给车，车照走、位置照收，不算离线；写成后接着做完
        async () =>
        {
            foreach (var (kind, status) in new[] { (DeviceTaskKind.PickUp, DeviceTaskStatus.Sent), (DeviceTaskKind.Straight, DeviceTaskStatus.Sent), (DeviceTaskKind.DropOff, DeviceTaskStatus.Sent),
                (DeviceTaskKind.Straight, DeviceTaskStatus.Accepted), (DeviceTaskKind.Straight, DeviceTaskStatus.Completed), (DeviceTaskKind.PickUp, DeviceTaskStatus.Completed) })
            {
                await using var s = new Site(offlineMs: 10000);
                await s.StartAsync();
                s.Car.Walk = true;
                s.Car.Goods.Add(Start);
                var locked = new TaskCompletionSource();
                int? sent = null;
                s.TaskWriteHangs = t =>
                {
                    if (sent is null && t.Kind == kind && t.Status == status && (kind != DeviceTaskKind.Straight || s.Job?.Segment == 2)) sent = s.Car.TaskNo;
                    return sent is null ? null : locked.Task;   // 从这一条起全卡住
                };
                s.Table.Add(1, Start, End);
                await s.RunUntilAsync(() => sent is not null);
                await s.RunAsync(40);
                bool quiet = s.Car.TaskNo == sent;
                var car = (await s.Runtime.QueryAsync()).Vehicles[0];
                locked.SetResult();
                s.TaskWriteHangs = null;
                await s.RunUntilAsync(() => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
                var bad = (await s.Runtime.QueryAsync()).Alarms.FirstOrDefault(a => a.Message.Contains("设备故障") || a.Message.Contains("离线"))?.Message;
                check(quiet && s.TaskClashes == 0 && bad is null && car.State is VehicleState.Working or VehicleState.Idle && s.Table.Done.Contains(1) && s.Car.Goods.SetEquals([End]) && s.Car.Done.Count(x => x == Types.Lift) == 1,
                    $"台账从 {kind} {status} 起卡住 20 秒：没写成的指令没发给车，位置照收、不算离线（{car.State}，在 {car.LastConfirmed.CellIdx}），写成后接着送完（{s.Job?.Status}，{bad ?? "没报故障"}）");
            }
        },
        // 送货指令写库报超时、还没发给车，路线就被取消：这条不算上一条指令，自动接着送
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            bool late = false;
            s.TaskWriteLate = t => late |= t.Kind == DeviceTaskKind.Straight && t.Status == DeviceTaskStatus.Sent && s.Job?.Segment == 2;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => late);
            await s.Runtime.ManualAsync(new ManualCommand.CancelRoute(1));
            s.TaskWriteLate = null;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            check(s.Table.Done.Contains(1) && s.Car.Goods.SetEquals([End]), $"送货指令还没发给车路线就取消：自动接着送，不转人工（{s.Job?.Status}）");
        },
        // 一直写不进：先停着等，满 1 分钟报一次故障，库好了自己接着做完
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            bool broken = false;
            s.TaskWriteFails = _ => broken;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Job is { Segment: 2 });
            broken = true;
            int Faults() => s.Runtime.QueryAsync().Result.Alarms.Count(a => a.Message.Contains("设备故障 PersistFailed"));
            await s.RunAsync(80);
            int early = Faults();
            await s.RunAsync(120);
            int late = Faults();
            broken = false;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            check(early == 0 && late == 1 && s.Table.Done.Contains(1), $"指令状态一直写不进：40 秒还没报，满 1 分钟报一次，库好了自己送完（{early} / {late}，{s.Job?.Status}）");
        },
        async () =>
        {
            // 指令写库报超时、其实写进去了，还没发出去路线就取消了：台账要补记取消，不能一直留着“已发出”
            await using var g = await GatewayRig.StartAsync(2, 3, new GrantAll(""));
            g.Tasks.Late = t => t.Status == DeviceTaskStatus.Sent;
            await g.Gateway.DispatchRouteAsync(1, g.Way("A", (2, 3), (3, 3), (4, 3)));
            await g.UntilAsync(() => g.Tasks.LoadActiveAsync().Result.Count == 1);
            await g.Gateway.CancelRouteAsync(1, CancelMode.FinishCurrentSegment);
            g.Tasks.Late = null;
            await g.UntilAsync(() => g.Tasks.LoadActiveAsync().Result.Count == 0);
            check(g.Has("A Cancelled") && g.Car.Done.Count == 0 && g.Tasks.LoadActiveAsync().Result.Count == 0, $"没发出去就取消的指令：台账补记取消（{g.Text}，还剩 {g.Tasks.LoadActiveAsync().Result.Count} 条）");
        },
        async () =>
        {
            // 人工登记等作废确认超时后，内核又派了新路线，执行器这时才确认作废：新路线不能跟着丢掉
            await using var g = await GatewayRig.StartAsync(2, 3, new GrantAll(""));
            g.Car.Hold = _ => true;
            await g.Gateway.DispatchRouteAsync(1, g.Way("A", (2, 3), (3, 3), (4, 3)));
            await g.UntilAsync(() => g.Car.Holding);
            await g.Gateway.InvalidateCommandsAsync(1, "INV", false);
            await g.Gateway.DispatchRouteAsync(1, g.Way("B", (4, 3), (5, 3), (6, 3)));
            g.Car.Hold = null;
            await g.UntilAsync(() => g.Has("B Completed"));
            check(g.Has("B Completed") && g.Car.Cell == 3 * W + 6, $"作废确认晚到：之后派的新路线照常走完（{g.Text}）");
        },
    ]);

    /// <summary>只有网关和假车：直接下发路线，看执行器怎么走</summary>
    private sealed class GatewayRig : IAsyncDisposable
    {
        public TcpVehicleGateway Gateway = null!; public CarSim Car = null!; public readonly TaskStore Tasks = new(_ => null);
        private readonly Clock _clock = new(); private readonly List<string> _seen = []; private GalaxisVehicleCodec _codec = null!;
        public bool Has(string s) { lock (_seen) return _seen.Contains(s); }
        public string Text { get { lock (_seen) return string.Join("、", _seen); } }
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Logs = new();
        public static async Task<GatewayRig> StartAsync(int x, int y, ISegmentPermitPort permits)
        {
            var map = new SiteMap(W, H, Enumerable.Range(0, W * H).Select(i => new CellMeta(i, i % W, i / W, CellType.Road)).ToArray(), Layers: [1]);
            var options = new GalaxisOptions { SwapXY = true, DefaultSpacingMm = 1000 };
            var wire = new GalaxisWireMap(map, options);
            var driver = new FourWayVehicleGalaxisDriver(null, null);
            var g = new GatewayRig { _codec = new GalaxisVehicleCodec(wire, options, _ => driver), Car = new CarSim(wire, y * W + x) };
            g.Gateway = new TcpVehicleGateway(map, new FourWayModelAdapter("m"), g._codec, g.Car, g.Tasks, g._clock, new VehicleGatewayOptions { TimerMs = 2, MailboxWarnDepth = 0, AckTimeoutMs = 3000, OfflineMs = 60000 }, log: g.Logs.Enqueue);
            g.Gateway.AttachPermitPort(permits);
            g.Gateway.TaskProgress += e => { lock (g._seen) g._seen.Add($"{e.RouteId} {e.Status}"); };
            g.Gateway.AddVehicle(1);
            await g.Gateway.RecoverAsync();
            await g.UntilAsync(() => g.Gateway.View(1)?.Cell is not null);
            return g;
        }
        public async Task UntilAsync(Func<bool> done)
        {
            for (int i = 0; i < 200 && !done(); i++)
            {
                _clock.Advance(500);
                Car.Step();
                Gateway.PostStatus(1, _codec.Decode(GalaxisCodec.EncodeStatus(Car.Status()))!);
                await Task.Delay(8);
            }
        }
        public Route Way(string id, params (int X, int Y)[] at) => new(id, [.. at.Select(p => new Pose(1, p.Y * W + p.X, TravelAxis.Main))], [null, .. at.Skip(1).Select(_ => new MoveAction(MoveKind.MoveStraight))], [], [], 0, 0, true);
        public ValueTask DisposeAsync() => Gateway.DisposeAsync();
    }

    /// <summary>作业已写成作废，业务单还没写成 900 就断电：重启后接着取消，不会当新单又派出去。status = 当时业务单的进度</summary>
    private static async Task CancelledThenRestartAsync(Action<bool, string> check, int status)
    {
        await using var s = new Site(faults: new Faults(1));
        await s.StartAsync();
        s.Coordinator.DispatchPaused = true;
        s.Car.Goods.Add(Start);
        s.Table.Add(1, Start, End);
        await s.RunUntilAsync(() => s.Table.Job(1) is not null && s.Job is { Status: JobStatus.New });
        await s.CancelOnlyAsync();
        for (int i = 0; i < 100 && s.Job is not { Status: JobStatus.Cancelled }; i++) await Task.Delay(10);
        bool left = s.Job is { Status: JobStatus.Cancelled } && s.Table.Has(1);
        s.Table.Set(1, r => r with { Status = status });
        await s.RestartAsync();
        await s.RunUntilAsync(() => !s.Table.Has(1));
        await s.RunAsync(20);
        check(left && s.Job is null or { Status: JobStatus.Cancelled } && s.Car.Goods.SetEquals([Start]) && !s.Car.Done.Contains(Types.Lift), $"取消写成作废、业务单还没改就重启（进度 {status}）：接着取消，不再派车");
    }

    /// <summary>任务号复用；取货途中、收尾途中要求取消</summary>
    public static Task CancelAsync(Action<bool, string> check) => RunCasesAsync(
    [
        // 车回了执行中但不动：看车报的状态，报“任务中”的多久都不算（取放货、转向慢）
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            s.Car.Hold = t => t == Types.Lift;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(80);
            check(!s.NoProgress, "车回了执行中、一直报任务中：40 秒也不算没进展");
            s.Car.Lazy = true;
            await s.RunAsync(30);
            check(!s.NoProgress, "车回了执行中却报空闲、不动：15 秒内先等");
            await s.RunAsync(20);
            check(s.NoProgress, "车回了执行中却报空闲、不动：过 20 秒报故障等人");
        },
        // 车刚到起点、桥接正要发取货指令时，人工点了取消
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            CancelJobState? cancel = null;
            s.Table.OnProgress = async status => { if (status == 2) cancel ??= (await s.CancelOnlyAsync()).State; };
            await s.RunUntilAsync(() => cancel is not null);
            await s.RunAsync(20);
            check(cancel == CancelJobState.Cancelled && !s.Car.Done.Contains(Types.Lift) && s.Car.Goods.SetEquals([Start]), $"发取货指令前刚好取消成功：不再顶升，货留在起点（{cancel}，车做完 {string.Join(",", s.Car.Done)}，托板{(s.Car.Raised ? "升着" : "放下")}）");
        },
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            CancelJobResult? cancel = null;
            s.BeforeService = async () => cancel ??= await s.CancelOnlyAsync();   // 指令已经在发，还没记进台账
            await s.RunUntilAsync(() => cancel is not null);
            check(cancel!.State == CancelJobState.Rejected, $"取货指令正在发、还没记进台账：取消被拒（{cancel.State} {cancel.Reason}）");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]) && s.Car.Rejected == 0, "取消被拒后：照常取货送到");
        },
        // 断线时车把活干完了，连回来那一刻不能按“很久没动”报故障
        async () =>
        {
            await using var s = new Site(offlineMs: 3000);
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            s.Car.Hold = t => t == Types.Lift;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(6);   // 车已回"收到"
            s.Silent = true;
            await s.RunAsync(130);
            s.Car.FinishHeld();
            s.Silent = false;
            await s.RunAsync(1);
            await Task.Delay(60);   // 刚连上、还没停稳两帧时，网关定时器先跑到
            await s.RunAsync(6);
            check(!s.NoProgress, "断线 65 秒、车已把活干完：连回来不误报没进展");
        },
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Count == 1);
            s.Table.Add(1, End, Start);
            await s.RunUntilAsync(() => s.Table.Done.Count == 2);
            check(s.Car.Goods.SetEquals([Start]) && s.Job is { JobId: not "RMS-1-1", ClaimVersion: 1, Status: JobStatus.Completed } && s.Store.Get("RMS-1-1")!.Status == JobStatus.Completed && s.Car.Rejected == 0, $"任务号复用，旧单已完成：新单照常派车送到（货在 {string.Join(",", s.Car.Goods)}，认领版本 {s.Job?.ClaimVersion}，车拒收 {s.Car.Rejected} 次）");
        },
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Coordinator.DispatchPaused = true;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Job(1) is not null);
            s.Table.Set(1, r => r with { Status = 900 });
            await s.RunUntilAsync(() => !s.Table.Has(1));
            s.Coordinator.DispatchPaused = false;
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => !s.Table.Has(1));
            check(s.Table.Done.SequenceEqual([1L]) && s.Car.Goods.SetEquals([End]), "任务号复用，旧单已取消：新单照常送到，不会跟着被取消");
        },
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Car.Hold = t => t == Types.Lift;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Car.Holding);
            s.Table.Set(1, r => r with { Status = 900 });
            await s.RunAsync(10);
            s.Car.Hold = null;
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            check(s.Table.Picked.SequenceEqual([1L]) && s.Table.Dropped.Count == 0 && s.Table.Status(1) == 900, "取货途中要求取消、取到了货：起点货位改为无货，作业转待人工");
            await s.IdleAsync();
            s.Car.SetCargo(false);
            await s.RunAsync(5);
            check((await s.StepAsync(KernelManualAction.UnbindJob)).Done, "货搬走后：可以确认解绑");
            await s.RunUntilAsync(() => !s.Table.Has(1));
            check(s.Job!.Status == JobStatus.Cancelled, "解绑后：取消自动办完，业务行删除");
        },
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Hold = t => t == Types.Lift;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Car.Holding);
            s.Table.Set(1, r => r with { Status = 900 });
            s.Car.Hold = null;
            await s.RunUntilAsync(() => s.Table.Remark(1)?.Contains("pickup.no_goods") == true);
            await s.RunAsync(20);
            check(s.Car.Raised && s.Job is { Status: JobStatus.ManualRequired, ClaimedBy: 1 }, "取货途中要求取消、开关报无货：托板不动，等人处理");
            s.Car.SetCargo(false);
            await s.RunAsync(5);
            check((await s.StepAsync(KernelManualAction.UnbindJob)).Done, "人放下托板后：可以解绑");
            await s.RunUntilAsync(() => !s.Table.Has(1));
            check(s.Job!.Status == JobStatus.Cancelled, "解绑后：取消自动办完");
        },
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Car.Hold = _ => true;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Car.Holding && s.Job is { Status: JobStatus.Dispatched });   // 先收到的可能是从轨道让开的移车
            var asked = await s.CancelByHandAsync();
            check(asked == CancelJobState.Closing, $"去取货路上人工取消：车没停稳，先收尾（{asked}：{s.CancelReason}，作业 {s.Job?.Status}，车在 {s.Car.Cell}，收到 {s.Car.Holding}）");
            await s.RestartAsync();
            s.Car.Hold = null;
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Cancelled } && !s.Table.Has(1));
            check(s.Car.Goods.SetEquals([Start]) && !s.Car.Done.Contains(Types.Lift), "收尾途中重启后端：取消不丢，不会又派车去取");
        },
        () => CancelledThenRestartAsync(check, 0),
        () => CancelledThenRestartAsync(check, 2),
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Picked.Count == 1);
            s.Car.Hold = _ => true;
            await s.RunUntilAsync(() => s.Car.Holding && s.Job is { Status: JobStatus.PickedUp });
            check(await s.CancelByHandAsync() == CancelJobState.Rejected && s.Job is { Status: JobStatus.PickedUp }, "载货途中人工取消：只拒绝，作业状态不变");
            s.Car.Hold = null;
            await s.RunUntilAsync(() => s.Table.Done.Count == 1);
            check(s.Car.Goods.SetEquals([End]), "载货途中人工取消被拒后：照常送到，不用人点重发");
        },
        async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Picked.Count == 1);
            s.Table.Set(1, r => r with { Status = 900 });
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            check(s.Table.Dropped.Count == 0 && s.Job!.ClaimedBy is not null, "载货途中 WMS 取消：不放货，转待人工，车和作业不解绑");
        },
    ]);

    /// <summary>每一步只认指令结果：车断电、传感器不准、后端重启时，已取货的作业停在当前步骤等人，不自动解绑</summary>
    /// <summary>货放好、业务行已删，作业还没来得及结束后端就断电：重启后车一报上来自己收尾，之前不报“请人工核对货物”；没有放完记录的照样马上报</summary>
    public static async Task CrashAfterFinishAsync(Action<bool, string> check)
    {
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            s.Table.CrashAfterFinish = true;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            var at = s.Job!.Status;
            s.Silent = true;
            await s.RestartAsync();
            await s.RunAsync(6);
            check(at == JobStatus.PickedUp && s.Events.All(e => !e.Contains("人工")), $"放完货刚好断电、重启后车还没报上来：先等车，不报人工（{at}；{string.Join("；", s.Events.TakeLast(2))}）");
            s.Silent = false;
            await s.RunUntilAsync(() => s.Job!.Status == JobStatus.Completed);
            check(s.Events.All(e => !e.Contains("人工")) && s.Car.Goods.Contains(End), "车一报上来：自己收尾，全程没报人工");
        }
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.PickedUp });
            s.Car.Hold = t => t == Types.Lower;
            await s.Table.CancelledAsync(new BusinessTask(1, 1, 3, 4, "", "", "C", 0, DateTime.Now, 1, "RMS-1-1"));
            await s.RunAsync(3);
            check(s.Events.Any(e => e.Contains("请人工核对货物")), "载着货、业务行被删：照样马上提示人工");
        }
    }

    /// <summary>认领没关完就断电：重启后补关，请求都结束，这张作业才归得了档；车还拿着的先不动，免得把车叫停</summary>
    public static async Task StaleClaimsAsync(Action<bool, string> check)
    {
        // 作业已写成完成，关闭记录没写进库就断电；重启后内存里没有这张作业
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Completed });
            await s.IdleAsync();
            long claim = s.Job!.ClaimVersion;
            await s.RestartAsync(() => { s.Kernel.ClaimFences.Clear(); s.Store = new InMemoryJobStore("s"); });
            await s.RunAsync(6);
            check(s.Kernel.ClaimFences.ContainsKey(("RMS-1-1", claim)) && s.Unarchivable("RMS-1-1").Count == 0, $"作业完成后没来得及关认领就断电：重启后补关，能归档（{string.Join("，", s.Unarchivable("RMS-1-1"))}）");
        }
        // 送货途中断电，作业不在了、车还拿着路线：不取消，走完空闲后再关
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Dispatched } && s.Car.Cell != Other);
            s.BridgeOff = true;
            await s.RestartAsync(() => s.Store = new InMemoryJobStore("s"));
            await s.RunAsync(1);
            bool orphan = s.Coordinator.OrphanVehicles.Contains(1), open = s.Unarchivable("RMS-1-1").Count > 0;
            await s.RunUntilAsync(() => s.Coordinator.OrphanVehicles.Count == 0);
            await s.RunAsync(2);
            var view = (await s.Runtime.QueryAsync()).Vehicles[0];
            check(orphan && open && !s.Kernel.MoveRequests.Values.Any(m => m.CancelRequested) && s.Unarchivable("RMS-1-1").Count == 0,
                $"重启后车还拿着没有作业的路线：先不关、不取消，车空闲后再补关（孤儿 {orphan}，当时没关 {open}，{view.LastEndedOutcome}，{string.Join("，", s.Unarchivable("RMS-1-1"))}）");
        }
        // 旧认领的请求规划途中断电，停在已准入；作业已换新认领接着做：旧的补成已结束，新的不受影响
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Dispatched });
            await s.RestartAsync(() =>
            {
                var now = s.Kernel.MoveRequests.Values.First(m => m.JobId == "RMS-1-1");
                s.Kernel.MoveRequests["OLD"] = now with { RequestId = "OLD", ClaimVersion = 99, State = MoveRequestState.Admitted, RouteId = null };
                s.Kernel.ClaimFences[("RMS-1-1", 99)] = new ClaimFenceRecord("RMS-1-1", 99, DateTime.UtcNow);
            });
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Completed });
            await s.IdleAsync();
            check(s.Kernel.MoveRequests["OLD"] is { State: MoveRequestState.Ended, Outcome: RequestOutcome.Cancelled } && s.Car.Goods.Contains(End) && s.Unarchivable("RMS-1-1").Count == 0,
                $"旧认领的请求停在已准入：重启后补成已取消，在做的认领照常送完，能归档（{string.Join("，", s.Unarchivable("RMS-1-1"))}）");
        }
    }

    private static async Task StepTestsAsync(Action<bool, string> check)
    {
        static async Task<Site> BeginAsync(int end = End) { var s = new Site(); await s.StartAsync(); s.Car.Goods.Add(Start); s.Table.Add(1, Start, end); return s; }
        static bool Held(Site s, int step) => s.Job is { Status: JobStatus.ManualRequired, ClaimedBy: 1 } && s.Table.Status(1) == step;

        var cases = new List<Func<Task>>();   // 各场景互不相干，同时跑；失败的一次全报出来
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.BreakSensor = cell => cell == End;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]) && !s.Car.Raised, "到终点时误报无货：照样下发放货，货真正放下才记完成");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(Far);
            s.Car.BreakSensor = cell => cell != Far;
            bool manual = false, empty = false;
            await s.RunUntilAsync(() =>
            {
                manual |= s.Job?.Status == JobStatus.ManualRequired;
                empty |= s.Car.SensorBroken && s.Job is { Status: JobStatus.PickedUp } && s.Runtime.QueryAsync().Result.Vehicles[0] is { RouteId: not null, Load: LoadState.Empty };
                return manual || s.Table.Done.Contains(1);
            });
            check(!manual && s.Car.Rejected == 0 && s.Car.Goods.SetEquals([Far]) && s.Table.Dropped.SequenceEqual([1L]), "送货途中误报无货：不停车，照样送到终点放下");
            check(!empty, "送货途中误报无货：内核一直按载货算路");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(Far);
            s.Car.BreakSensor = _ => true;
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            s.Car.SensorBroken = true;
            await s.RunAsync(5);
            await s.RestartAsync();
            s.Car.Hold = null;
            bool manual = false;
            await s.RunUntilAsync(() => { manual |= s.Job?.Status == JobStatus.ManualRequired; return manual || s.Table.Done.Contains(1); });
            check(!manual && s.Car.Goods.SetEquals([Far]) && s.Car.Rejected == 0, "送货途中误报无货、又重启后端：自动接着送到，不用人工");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.SensorBroken = true;
            await s.RunUntilAsync(() => s.Table.Remark(1)?.Contains("pickup.no_goods") == true);
            await s.RunAsync(30);
            check(Held(s, 2) && s.Car.Raised && s.Car.Cell == Start && s.Table.Picked.Count == 0, "取完货开关报无货：保持原样，停在第 2 步，任务上提示");
            await s.RestartAsync();
            await s.RunAsync(30);
            check(Held(s, 2) && s.Car.Raised && s.Table.Remark(1)!.Contains("pickup.no_goods"), "取完货开关报无货、又重启后端：仍保持原样，提示还在");
            s.Car.SensorBroken = false;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]) && s.Table.Picked.SequenceEqual([1L]) && s.Car.Rejected == 0 && s.Car.Done.Count(t => t == Types.Lift) == 1, "人处理好开关、报有货：自动出发送到终点，不用重发，不重复顶升");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();
            await s.RunUntilAsync(() => Held(s, 3));
            check(true, "载货行驶中车断电重启：没有完成记录，停在第 3 步，不解绑");
            check(s.Runtime.QueryAsync().Result.Alarms.Any(a => a.Kind == AlarmKind.ManualCheckRequired && a.Message.Contains("RMS-1-1")), "停在当前步骤：写报警记录");
            await s.RunAsync(60);
            check(Held(s, 3), "载货行驶中车断电重启：车况正常也不自动走");
            check(await s.ResendAsync(null) is { Done: false } r1 && r1.Message.Contains("确认货"), "没说货在哪：不能重发");
            check(await s.ResendAsync(false) is { Done: false }, "货明明在车上却说已放下：重发被拒绝");
            s.Car.SetCargo(false); await s.IdleAsync(); await s.RunAsync(5);
            check(await s.ResendAsync(false) is { Done: false } r && r.Message.Contains("不在终点"), "货不在车上、车也不在终点：不能重发");
            s.Car.SetCargo(true); s.Car.SensorBroken = true; await s.RunAsync(5);
            check(await s.StepAsync(KernelManualAction.UnbindJob) is { Done: false }, "送货途中托板没放下：开关误报无货也不能确认解绑");
            s.Car.Hold = null;
            check((await s.ResendAsync(true)).Done, "重发第 3 步：开关误报无货也能重发，从当前位置重新算路");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]), "重做第 3 步：货送到终点");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            await s.RestartAsync();
            s.Car.Hold = null;
            bool manual = false;
            await s.RunUntilAsync(() => { manual |= s.Job?.Status == JobStatus.ManualRequired; return s.Table.Done.Contains(1); });
            check(!manual && s.Car.Goods.SetEquals([End]) && s.Table.Picked.Count == 1, "只重启后端、车没断电：自动接着送到，不用人工");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle(); s.Car.SetCargo(false);   // 车重启后托板、货物都报空，同 RMS-25405
            await s.RestartAsync();
            s.Car.Hold = null;
            await s.RunUntilAsync(() => s.Job?.Status == JobStatus.ManualRequired);
            await s.RunAsync(60);
            check(Held(s, 3), "后端和车都重启、车报无货：转人工，不自动解绑");
            s.Car.SetCargo(true);
            await s.RunAsync(60);
            check(Held(s, 3), "车又报有货：仍等人工，不自动续送");
            check(await s.StepAsync(KernelManualAction.UnbindJob) is { Done: false }, "车上有货：不能确认解绑");
            s.Car.SetCargo(false);
            await s.RunAsync(5);
            check((await s.StepAsync(KernelManualAction.UnbindJob)).Done && s.Job!.ClaimedBy is null, "货搬走后：人工确认解绑");
            check(await s.ResendAsync(true) is { Done: false } r && r.Message.Contains("重新绑定"), "解绑后：先绑车才能重发");
            check(await s.StepAsync(KernelManualAction.RebindJob) is { Done: false }, "车上没有货：不能绑回送货中的作业");
            s.Car.SetCargo(true);
            await s.RunAsync(5);
            check((await s.StepAsync(KernelManualAction.RebindJob)).Done && Held(s, 3), "车上有货：不填车号，自动绑回原来的车，停在第 3 步");
            check((await s.ResendAsync(true)).Done, "绑回后：重发第 3 步");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]), "绑回后：货送到终点");
        });
        foreach (bool lifted in new[] { false, true })
            cases.Add(async () =>
            {
                await using var s = await BeginAsync();
                s.Car.Hold = t => t == Types.Lift;
                await s.RunUntilAsync(() => s.Car.Holding);
                await s.RunAsync(5);
                if (lifted) s.Car.FinishHeld();
                s.Car.PowerCycle();
                await s.RunUntilAsync(() => Held(s, 2));
                await s.RunAsync(60);
                check(Held(s, 2), $"取货指令结果不明（货{(lifted ? "已" : "没")}顶起）：停在第 2 步，不退回排队");
                s.Car.Hold = null;
                check(await s.ResendAsync(!lifted) is { Done: false } && (await s.ResendAsync(lifted)).Done, lifted ? "货已顶起：确认货在车上才能重发，接着去终点" : "货没顶起：确认货不在车上才能重发，重新取货");
                await s.RunUntilAsync(() => s.Table.Done.Contains(1));
                check(s.Table.Picked.Count == 1 && s.Car.Goods.SetEquals([End]), "处理后：接着送到终点，取货只回写一次");
            });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Hold = t => t == Types.Lower;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.FinishHeld(); s.Car.PowerCycle();
            await s.RunUntilAsync(() => Held(s, 4));
            check(!s.Table.Done.Contains(1), "货已放下但结果丢了：不自动记完成");
            await s.IdleAsync();
            check(await s.ResendAsync(true) is { Done: false }, "货已放下却说在车上：重发被拒绝");
            check((await s.ResendAsync(false)).Done && s.Table.Dropped.SequenceEqual([1L]) && s.Table.Done.SequenceEqual([1L]), "人工确认第 4 步：回写货位并完成，只一次");
            check(s.Store.Get("RMS-1-1")!.Status == JobStatus.Completed, "人工确认第 4 步：作业结束");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Hold = t => t == Types.Lower;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();
            await s.RunUntilAsync(() => Held(s, 4));
            await s.IdleAsync();
            s.Car.Hold = null;
            check((await s.ResendAsync(true)).Done, "放货没做、货还在车上：可以重发第 4 步");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]) && s.Table.Dropped.SequenceEqual([1L]), "重发第 4 步：重新放货并完成，只回写一次");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();
            await s.RunUntilAsync(() => Held(s, 3));
            s.Car.PlaceByHand(End);
            await s.RunAsync(10);
            await s.IdleAsync();
            check((await s.ResendAsync(false)).Done && s.Table.Done.SequenceEqual([1L]) && s.Table.Dropped.SequenceEqual([1L]), "第 3 步停住后人工把车开到终点放了货：重发直接完成作业");
            check(s.Store.Get("RMS-1-1")!.Status == JobStatus.Completed, "人工送完：作业结束");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower);
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();
            s.Car.Hold = null;
            bool manual = false;
            await s.RunUntilAsync(() => { manual |= s.Job?.Status == JobStatus.ManualRequired; return s.Table.Done.Contains(1); });
            check(!manual, "去起点途中车断电：自动退回排队重派，不用人工");

            await s.RunUntilAsync(() => s.Car.Cell == End);
            await s.Runtime.SetGoodsStateAsync(End, false);   // 账上没货，车上方却有货
            await s.RunAsync(10);
            s.Car.Goods.Add(Start);
            s.Table.Add(2, Start, Empty);
            await s.RunAsync(60);
            check(s.Store.Get("RMS-2-2") is { Status: JobStatus.New } && s.Runtime.QueryAsync().Result.Alarms.Any(a => a.Kind == AlarmKind.ManualCheckRequired && a.Message.Contains("账上没有货")), "上方的货来历不明：报警，不派新任务");
            await s.Runtime.SetGoodsStateAsync(End, true);
            await s.RunUntilAsync(() => s.Table.Done.Contains(2));
            check(true, "核对改账后：恢复派车");
        });

        await RunCasesAsync(cases);
    }

    private const int Dock = 6 * W + 8, Dock2 = 6 * W + 10, Deep = 3 * W + 5, Mid = 2 * W + 5, Outer = 1 * W + 5, Park = 7 * W + 1, Shelf = 6 * W + 1;

    /// <summary>同一通道出入库先后、小黑屋、改终点：单通道深 3（Outer → Mid → Deep，只有 Outer 那头通主轨道），一台车</summary>
    public static async Task LaneAsync(Action<bool, string> check)
    {
        static async Task<Site> BeginAsync(bool shelf = false) { var s = new Site(lane: true, shelf); await s.StartAsync(); return s; }
        string? Code(Site s) => s.Table.Remark(1) is { } t && t.StartsWith('{') ? System.Text.Json.JsonDocument.Parse(t).RootElement.GetProperty("code").GetString() : null;
        var cases = new List<Func<Task>>();
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Goods.Add(Dock);
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep)));   // 里侧的货还在输送线上，没有四向车任务
            s.Table.Add(1, Dock, Mid);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised);
            check(Code(s) == "lane.wait_inner" && s.Table.Remark(1)!.Contains(s.Table.Code(Deep)), "里侧的货还在输送线上：先取货再去小黑屋等，原因写进备注");
            await s.RunAsync(60);
            check(s.Car.Cell == Park && s.Job is { Status: JobStatus.PickedUp, ClaimedBy: 1 } && s.Table.Dropped.Count == 0, "里侧没放好：一直在小黑屋等，不放货");
            s.Table.Controls.Clear(); s.Car.Goods.Add(Deep);
            await s.Runtime.SetGoodsStateAsync(Deep, true);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([Mid, Deep]), "里侧放好后：车自动接着送，放到自己的货位");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Goods.Add(Dock);
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep)));
            s.Table.Add(1, Dock, Mid);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.PickedUp });
            s.RecordsBroken = true;   // 取完货要去小黑屋等，但读不出指令记录
            List<Alarm> Told() => s.Runtime.QueryAsync().Result.Alarms.Where(a => a.Kind == AlarmKind.ManualCheckRequired && a.Message.Contains("一直出错")).ToList();
            await s.RunAsync(110);
            check(Told().Count == 0 && s.Job is { Status: JobStatus.PickedUp }, "驮货等待一直出错不到 1 分钟：不报警");
            await s.RunAsync(240);
            check(Told() is [{ RmsId: 1 } a] && a.Message.Contains("RMS-1-1") && a.Message.Contains("驮货等待") && a.Message.EndsWith("测试：读指令记录超时"), "驮货等待一直出错：满 1 分钟报一次，写清步骤和原因");
            s.RecordsBroken = false;
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised);
            check(Told().Count == 1, "读得出来以后：马上去小黑屋等，不再报");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Goods.UnionWith([Dock, Deep]);
            await s.Runtime.SetGoodsStateAsync(Deep, true);
            s.Table.Add(1, Dock, Mid);
            await s.RunUntilAsync(() => s.Car.Raised && s.Car.Cell != Dock);
            int at = s.Car.Cell;
            s.Car.Goods.Remove(Deep);
            await s.Runtime.SetGoodsStateAsync(Deep, false);
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep)));   // 车已经在送的路上，WMS 又下了更里侧的单
            await s.RunUntilAsync(() => s.Car.Cell == Park);
            await s.RunAsync(60);
            check(s.Car.Cell == Park && s.Job is { Status: JobStatus.PickedUp, ClaimedBy: 1 } && s.Table.Dropped.Count == 0 && Code(s) == "lane.wait_inner", $"送货途中 WMS 又下了更里侧的单：车从 {at} 改去小黑屋等，不放货、不转人工");
            s.Table.Controls.Clear(); s.Car.Goods.Add(Deep);
            await s.Runtime.SetGoodsStateAsync(Deep, true);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([Mid, Deep]) && s.Table.Dropped.Count == 1, "里侧放好后：车自动接着送完，只放一次货");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Goods.Add(Dock);
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep)));
            s.Table.Add(1, Dock, Mid);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised);
            s.Table.Controls.Clear(); s.Car.Goods.Add(Dock2); s.Table.Add(2, Dock2, Deep);   // 里侧那一单到了，场上只有这台驮着货的车，没人做
            await s.RunUntilAsync(() => s.Policy.Last?.Jobs.Any(j => j is { JobId: "RMS-2-2", Priority: int.MaxValue }) == true);
            var car = s.Policy.Last!.Vehicles.Single();
            check(DispatchEligibility.CanWork(car, 80, StrategyConfig.Default().Charging) && !DispatchEligibility.IsCandidate(car), "驮着货等里侧的车：算本层有车，但不派新单；它等的那一单排到最前");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Goods.Add(Dock);
            s.Table.Add(1, Dock, Outer);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised && Code(s) == "lane.inner_empty");
            check(true, "里侧空着、没有任务：不放货，去小黑屋等，提示里侧空着");
            bool Alarmed() => s.Runtime.QueryAsync().Result.Alarms.Any(a => a.Kind == AlarmKind.ManualCheckRequired && a.Message.Contains("RMS-1-1") && a.Message.Contains("已等待"));
            for (int i = 0; i < 3; i++) await s.RunAsync(500);
            check(!Alarmed() && Code(s) == "lane.inner_empty", "等了 10 分钟以上：只在任务上提示，不报警");
            check(await s.ChangeEndAsync(Park) is { Done: false } && await s.ChangeEndAsync(Outer) is { Done: false }, "改终点：避让点、原终点都被拒绝");
            check((await s.ChangeEndAsync(Deep)).Done && s.Table.End(1) == s.Table.Code(Deep), "改终点：改到最里侧，业务表一起改");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([Deep]), "改终点后：车自动去新终点放货");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Goods.UnionWith([Deep, Outer]);
            await s.Runtime.SetGoodsStateAsync(Deep, true); await s.Runtime.SetGoodsStateAsync(Outer, true);
            s.Table.Add(1, Deep, Dock);
            await s.RunUntilAsync(() => Code(s) == "lane.blocked");
            await s.RunAsync(40);
            check(s.Job is { Status: JobStatus.New } && s.Table.Remark(1)!.Contains(s.Table.Code(Outer)), "出库被外侧的货挡住：不派车，提示是哪个货位");
            s.Table.Add(2, Outer, Dock2);
            await s.RunUntilAsync(() => Code(s) == "lane.wait_outbound");
            check(true, "外侧也有出库任务：提示等外侧先出库");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Table.Done.SequenceEqual([2L, 1L]) && s.Car.Goods.SetEquals([Dock, Dock2]), "出库：外侧先取，里侧后取");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Goods.Add(Dock);
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep)));
            s.Table.Add(1, Dock, Mid);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised);
            await s.RestartAsync();
            await s.RunAsync(100);
            check(s.Car.Cell == Park && s.Job is { Status: JobStatus.PickedUp, ClaimedBy: 1 } && s.Table.Dropped.Count == 0, "在小黑屋等时重启后端：接着等，不放货、不转人工");
            s.Table.Controls.Clear(); s.Car.Goods.Add(Deep);
            await s.Runtime.SetGoodsStateAsync(Deep, true);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([Mid, Deep]), "重启后里侧放好：照样接着送完");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Goods.Add(Dock);
            s.Table.Add(1, Dock, Mid);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised && Code(s) == "lane.inner_empty");
            await s.RunAsync(100);
            check(s.Table.Dropped.Count == 0 && s.Table.Remark(1)!.Contains(s.Table.Code(Deep)), "里侧空着又没任务：只提示，不自动放外侧");
            await s.Runtime.SetGoodsStateAsync(Deep, true);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([Mid]), "人把里侧改成有货后：外侧自动接着放");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(shelf: true);
            s.Car.Goods.Add(Shelf);
            await s.Runtime.SetGoodsStateAsync(Shelf, true);
            s.Table.Add(1, Shelf, Mid);
            await s.RunUntilAsync(() => Code(s) == "lane.inner_empty");
            await s.RunAsync(60);
            check(s.Job is { Status: JobStatus.New } && s.Car.Goods.SetEquals([Shelf]) && s.Table.Picked.Count == 0 && !s.Car.Raised, "移库终点放不了：不派车、不取货");
            await s.Runtime.SetGoodsStateAsync(Deep, true);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Dispatched });
            await s.Runtime.SetGoodsStateAsync(Outer, true);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.New, ClaimedBy: null });
            check(s.Car.Goods.SetEquals([Shelf]) && Code(s) == "lane.blocked", "移库派了车、还没取货时终点被堵：放回待派");
            await s.Runtime.SetGoodsStateAsync(Outer, false);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([Mid]), "移库终点能放了：再派车做完");
        });
        await RunCasesAsync(cases);
    }

    /// <summary>站台：没有货不派车去取；放不下就驮着货在外面等，能放了再送；取放货之前读到的结果不算数</summary>
    public static async Task PortsAsync(Action<bool, string> check)
    {
        const int In = 0 * W + 4, Out = 7 * W + 10, Out2 = 0 * W + 10;   // 通道上的格当站台
        var cases = new List<Func<Task>>();
        cases.Add(async () =>
        {
            var station = new Station { Drop = StationState.Goods };
            await using var s = new Site(stations: station);
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, Out);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.PickedUp } && s.Table.Remark(1)?.Contains("port.goods") == true);
            await s.RunAsync(60);
            check(s.Table.Dropped.Count == 0 && s.Car.Raised && s.Car.Cell != Out, "出口有货：车驮着货在外面等，不进口");
            check(s.Table.Remark(1)!.Contains("since") && s.Table.Failed.Count == 0, "出口有货：写明原因和从什么时候开始等，不转人工");
            station.Drop = StationState.Ready;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([Out]) && s.Car.Rejected == 0, "出口清空：接着送完");
        });
        cases.Add(async () =>
        {
            var station = new Station { Pick = StationState.Empty };
            await using var s = new Site(stations: station);
            await s.StartAsync();
            s.Car.Goods.Add(In);
            s.Table.Add(1, In, End);
            await s.RunUntilAsync(() => s.Table.Remark(1)?.Contains("port.empty") == true);
            await s.RunAsync(30);
            check(!s.Car.Done.Contains(Types.Lift) && s.Job is { Status: JobStatus.New, ClaimedBy: null }, "入口还没货：不派车");
            station.Pick = StationState.Ready;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]), "入口到货：派车取走送到货位");
        });
        cases.Add(async () =>
        {
            var station = new Station();
            await using var s = new Site(stations: station);
            await s.StartAsync();
            s.Car.Goods.UnionWith([Start, Empty]);
            s.Table.Add(1, Start, Out);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            station.Gate = new TaskCompletionSource();   // 从现在起读不回结果
            await s.RunAsync(4);
            s.Table.Add(2, Empty, Out);
            await s.RunUntilAsync(() => s.Store.Get("RMS-2-2") is not null);
            s.Coordinator.SetStations(new Dictionary<(string, bool), StationState> { [("RMS-2-2", true)] = StationState.Ready }, stamp: 0);   // 上一车放货之前读的
            await s.RunAsync(60);
            check(!s.Table.Dropped.Contains(2) && s.Car.Cell != Out, "检测结果是上一车放货之前读的：不凭它放行");
            s.Car.Goods.Remove(Out);
            var gate = station.Gate; station.Gate = null; gate.SetResult();
            await s.RunUntilAsync(() => s.Table.Done.Contains(2));
            check(s.Car.Rejected == 0, "重新读到能放：接着送完");
        });
        cases.Add(async () =>
        {
            var station = new Station { Drop = StationState.Unreadable };
            await using var s = new Site(stations: station);
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, Out2);
            await s.RunUntilAsync(() => s.Table.Remark(1)?.Contains("port.error") == true);
            await s.RunAsync(40);
            check(s.Table.Dropped.Count == 0, "出口读不到：不放行");
        });
        cases.Add(async () =>
        {
            var station = new Station { Pick = StationState.Empty };
            await using var s = new Site(stations: station);
            await s.StartAsync();
            s.Table.Add(1, In, End);
            await s.RunUntilAsync(() => s.Table.Remark(1)?.Contains("port.empty") == true);
            s.Table.ScanFails = true;   // 重启后业务表一直读不到：这张单还能不能派，没有任何依据
            await s.RestartAsync();
            await s.RunAsync(40);
            check(s.Job is { Status: JobStatus.New, ClaimedBy: null }, $"重启后业务表还没读到：不派新单（{s.Job?.Status} 车{s.Job?.ClaimedBy}，车在 {s.Car.Cell}；{string.Join(" / ", s.Coordinator.AlarmsSnapshot().TakeLast(4))}）");
            s.Table.ScanFails = false;
            s.Car.Goods.Add(In);
            station.Pick = StationState.Ready;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]) && s.Car.Rejected == 0, "业务表读到了：自动恢复派车");
        });
        cases.Add(async () =>
        {
            await using var s = new Site(stations: new Station());
            await s.StartAsync();
            s.Car.Goods.Add(In);
            s.Table.Add(1, In, End);
            s.Table.Add(2, In, Far);
            await s.RunUntilAsync(() => s.Table.Remark(2)?.Contains("start.duplicate") == true);
            await s.RunAsync(30);
            check(new[] { "RMS-1-1", "RMS-2-2" }.All(id => s.Store.Get(id) is { Status: JobStatus.New, ClaimedBy: null }), "同一入口有两张待取的单：两张都不派");
            check(s.Table.Remark(1)?.Contains("start.duplicate") == true && s.Table.Remark(2)?.Contains("start.duplicate") == true, "同一入口有两张待取的单：两张任务上都有提示");
            await s.CancelByHandAsync();
            await s.RunUntilAsync(() => s.Table.Done.Contains(2));
            check(s.Car.Goods.SetEquals([Far]) && s.Car.Rejected == 0, "取消一张后：另一张自动派车送到");
        });
        await RunCasesAsync(cases);
    }

    /// <summary>
    /// 车还在做上一条路线的最后一条指令，内核连着换了两次路线：中间那条已放行 2 格，最后一条从那一格接着走。
    /// 车要先走完中间那 2 格再换，不能直接丢掉中间那条
    /// </summary>
    public static async Task SwitchTwiceAsync(Action<bool, string> check)
    {
        await using var g = await GatewayRig.StartAsync(2, 3, new GrantAll("B"));   // B 已经被换掉，内核不再给它放行
        g.Car.Hold = _ => true;
        await g.Gateway.DispatchRouteAsync(1, g.Way("A", (2, 3), (3, 3), (4, 3)));
        await g.UntilAsync(() => g.Car.Holding);
        await g.Gateway.DispatchRouteAsync(1, g.Way("B", (4, 3), (5, 3), (6, 3), (7, 3), (8, 3)));
        await g.Gateway.DispatchRouteAsync(1, g.Way("C", (6, 3), (7, 3)));
        g.Car.Hold = null;
        await g.UntilAsync(() => g.Has("C Completed") || g.Text.Contains("Rejected"));
        check(g.Car.Cell == 3 * W + 7 && g.Has("C Completed") && !g.Text.Contains("Rejected") && !g.Text.Contains("Cancelled"), $"连着换两次路线：先走完中间那条已放行的格，再走最后一条（车在 {g.Car.Cell % W},{g.Car.Cell / W}，{g.Text}）");
    }

    private sealed class GrantAll(string except) : ISegmentPermitPort
    {
        public Task<SegmentPermitResult> RequestPermitAsync(int rmsId, string routeId, int fromStep, int toStep, CancellationToken ct = default) =>
            Task.FromResult<SegmentPermitResult>(routeId == except ? new SegmentPermitResult.Hold(new PermitBlocker(null, fromStep, WaitReason.RouteExpired)) : new SegmentPermitResult.Grant(toStep));
        public event Action<PermitPush>? PermitAvailable { add { } remove { } }
    }

    private sealed class Station : IStationCheckPort
    {
        public volatile StationState Pick, Drop;
        public volatile TaskCompletionSource? Gate;
        public volatile bool Fails;   // 检测整个出错
        public async Task<IReadOnlyDictionary<StationCheckRequest, StationResult>> CheckAsync(IReadOnlyList<StationCheckRequest> items)
        {
            if (Gate is { } g) await g.Task;
            if (Fails) throw new TimeoutException("测试：站台检测出错");
            return items.ToDictionary(x => x, x => new StationResult(x.Drop ? Drop : Pick));
        }
    }

    /// <summary>回告 WMS“开始执行”没成功、卡住，都不影响取货；后台一直重试，成功一次就停</summary>
    public static Task StartReportAsync(Action<bool, string> check) => RunCasesAsync(
    [
        async () =>
        {
            await using var s = await OrderAsync(_ => throw new TimeoutException("测试：WMS 不通"));
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            int warned = s.Events.Count(e => e.Contains("回告 WMS"));
            check(s.Car.Goods.SetEquals([End]) && s.Car.Rejected == 0 && s.Table.Written() == "放货 1", $"回告“开始”一直失败：照常取货、送到（{s.Table.Written()}）");
            check(warned == 1 && s.Table.Failed.GetValueOrDefault(1, "") == "", $"回告“开始”一直失败：日志一分钟只写一次，不转人工（写了 {warned} 次）");
        },
        async () =>
        {
            await using var s = await OrderAsync(no => no <= 4 ? throw new TimeoutException("测试：WMS 不通") : Task.CompletedTask);
            s.Car.Hold = t => t == Types.Lower;   // 在终点多停一会儿，等它重试
            await s.RunUntilAsync(() => s.Table.Written() != "");
            check(s.Table.Picked.Contains(1) && s.Table.StartTries == 5, $"回告“开始”失败 4 次后好了：取完货以后还接着重试（试了 {s.Table.StartTries} 次）");
            s.Car.Hold = null;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Table.Written() == "开始 1，放货 1" && s.Table.StartTries == 5, $"回告“开始”成功一次后不再回告（{s.Table.Written()}，试了 {s.Table.StartTries} 次）");
        },
        async () =>
        {
            var stuck = new TaskCompletionSource();
            await using var s = await OrderAsync(_ => stuck.Task);
            await s.RunUntilAsync(() => s.Car.Done.Contains(Types.Lower));
            check(s.Table.Picked.Contains(1) && s.Table.StartTries == 1, $"回告“开始”卡住不返回：照常取货、送到，同一张单只有一个回告在途（{s.Table.StartTries}）");
            await s.RunAsync(20);
            check(s.Table.Written() == "", "回告“开始”还卡着：放货回写先等它，不然 WMS 上“已送到”会被改回“执行中”");
            stuck.SetResult();
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Table.Written() == "开始 1，放货 1", $"卡住的回告返回以后：先“开始”后放货，自动收尾（{s.Table.Written()}）");
        },
        async () =>
        {
            await using var s = await OrderAsync(_ => Task.CompletedTask);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            await s.RunAsync(5);
            s.Table.Add(1, End, Start);
            await s.RunUntilAsync(() => s.Table.Done.Count == 2);
            check(s.Table.Written() == "开始 1，放货 1，开始 1，放货 1", $"任务号再用：新单重新回告“开始”（{s.Table.Written()}）");
        },
        async () =>
        {
            await using var s = await OrderAsync(_ => Task.CompletedTask);
            s.Car.Hold = t => t == Types.Lift;
            await s.RunUntilAsync(() => s.Table.Written() == "开始 1");
            s.Car.Hold = null;
            s.Table.Set(1, r => r with { Status = 900 });
            await s.RunUntilAsync(() => !s.Table.Has(1) || s.Car.Raised);
            if (s.Table.Has(1)) s.Table.Drop(1);   // 已经取上来的：业务行直接被删
            await s.RunAsync(3);
            check(s.StartsLeft == 0, "单子取消、业务行没了：回告记录清掉，任务号再用不会被当成回告过");
        },
        async () =>
        {
            var stuck = new TaskCompletionSource();
            await using var s = await OrderAsync(_ => stuck.Task);
            s.Car.Hold = _ => true;
            await s.RunUntilAsync(() => s.Table.StartTries == 1 && s.Car.Holding);
            await s.CancelByHandAsync();
            s.Car.Hold = null;
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Cancelled });
            await s.RunAsync(20);
            check(s.Table.Has(1), "回告“开始”还没返回就取消：作业先作废，业务单等回告完了再结束，两边不会互相等锁");
            stuck.SetResult();
            await s.RunUntilAsync(() => !s.Table.Has(1));
            check(s.Table.StartTries == 1, "回告返回以后：业务单自动结束，不再回告");
        },
        async () =>
        {
            bool down = true;
            await using var s = await OrderAsync(_ => down ? throw new TimeoutException("测试：WMS 不通") : Task.CompletedTask);
            s.Car.Hold = t => t == Types.Lower;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RestartAsync();
            down = false;
            await s.RunUntilAsync(() => s.Table.Written() != "");
            s.Car.Hold = null;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Table.Written() == "开始 1，放货 1", $"送货途中重启后端：没回告成的接着回告（{s.Table.Written()}）");
        },
        async () =>
        {
            foreach (bool fail in new[] { false, true })
            {
                var (saving, starting) = (new TaskCompletionSource(), new TaskCompletionSource());
                await using var s = await OrderAsync(_ => starting.Task);
                s.Table.BeforeProgress = () => saving.Task;
                await s.RunUntilAsync(() => s.Table.StartTries == 1);
                var drain = s.DrainAsync();
                await Task.Delay(100);
                bool waits = !drain.IsCompleted;
                if (fail) saving.SetException(new TimeoutException("测试：写库超时")); else saving.SetResult();
                await Task.Delay(100);
                waits &= !drain.IsCompleted;   // 还有“开始执行”没回告完
                starting.SetResult();
                var left = await drain;
                check(waits && (fail ? left.Count == 1 && left[0].Contains("RMS-1-1") && left[0].Contains("进度") : left.Count == 0), $"停机：等业务桥接在写的都有结果，没写成的说出是哪张单（{string.Join("、", left)}）");
            }
        },
        async () =>
        {
            await using var s = await OrderAsync(_ => Task.CompletedTask);
            await s.RunUntilAsync(() => s.Table.Status(1) == 1);
            s.Table.Set(1, r => r with { Status = 901 });   // 别处刚把业务单标成人工完成，桥接还没读到
            var said = await s.CancelByHandAsync();
            check(said == CancelJobState.Rejected && s.CancelReason.Contains("业务行") && s.Table.Status(1) == 901, $"业务单刚被人工完成就点取消：没写成就说没取消，不当成写好了（{s.CancelReason}）");
            await s.RunUntilAsync(() => !s.Table.Has(1));
            check(s.Job is null or { Status: JobStatus.Cancelled }, "读到新的状态后：按人工完成收尾");
        },
    ]);

    /// <summary>一台车、一张 起点 → 终点 的单，回告“开始”按 onStart 出事</summary>
    private static async Task<Site> OrderAsync(Func<int, Task> onStart)
    {
        var s = new Site();
        await s.StartAsync();
        s.Car.Goods.Add(Start);
        s.Table.OnStart = onStart;
        s.Table.Add(1, Start, End);
        return s;
    }

    private static async Task RunCasesAsync(List<Func<Task>> cases)
    {
        var failed = new List<string>();
        await Task.WhenAll(cases.Select(async run => { try { await run(); } catch (Exception ex) { lock (failed) failed.Add(ex.Message); } }));
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed));
    }

    /// <summary>照常派车，另外记下最近一次派车看到的快照</summary>
    private sealed class Recorder(IDispatchPolicy inner) : IDispatchPolicy
    {
        public volatile StrategySnapshot? Last;
        public AssignmentResult Assign(StrategySnapshot snap, ITrialPlanner planner, DispatchBudget budget) { Last = snap; return inner.Assign(snap, planner, budget); }
    }

    private sealed partial class Site : IAsyncDisposable
    {
        public readonly Table Table; public readonly CarSim Car; public readonly GalaxisVehicleCodec Codec;
        public IJobStore Store = new InMemoryJobStore("s"); public DispatchCoordinator Coordinator = null!; public Recorder Policy = null!;
        public readonly List<(int, bool)> GoodsChanged = [];
        private readonly Clock _clock = new();
        private readonly TaskStore _tasks; private readonly InMemoryKernelStore _kernel = new();
        private readonly SiteMap _map; private readonly CellCodeIndex _codes;
        private TcpVehicleGateway _gateway = null!; private SiteRuntime _rt = null!; private BusinessBridge _bridge = null!;
        private int _now;
        private readonly bool _lane;
        public Task<IReadOnlyList<string>> DrainAsync() => _bridge.DrainAsync();
        public Task<(bool Done, string Message)> ChangeEndAsync(int cell) => _bridge.ChangeEndAsync("RMS-1-1", _codes.CodeOf(cell));
        public SiteRuntime Runtime => _rt;
        /// <summary>收到这一帧以后，车算不算在动</summary>
        public async Task<bool> MovingAsync(GalaxisCodec.Status st)
        {
            _gateway.PostStatus(1, Codec.Decode(GalaxisCodec.EncodeStatus(st))!);
            await Task.Delay(50);
            return _gateway.View(1)!.Moving;
        }
        public JobRecord? Job => Store.Get(Table.JobOf(1));
        public IReadOnlyList<string> Events => _bridge.Events;
        /// <summary>桥接还记着几张单的回告</summary>
        public int StartsLeft => ((System.Collections.IDictionary)typeof(BusinessBridge).GetField("_starts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(_bridge)!).Count;
        public Task<(bool Done, string Message)> StepAsync(KernelManualAction action) => _bridge.ManualStepAsync(action, "RMS-1-1");
        public string CancelReason = "";
        /// <summary>界面上点取消作业</summary>
        public async Task<CancelJobState> CancelByHandAsync(string id = "RMS-1-1")
        {
            var res = await Coordinator.CancelByHandAsync(id, _now, "测试", () => _bridge.MarkCancelledAsync(id, "tester"));
            CancelReason = res.Reason;
            return res.State;
        }
        /// <summary>只撤作业，还没来得及写业务行</summary>
        public Task<CancelJobResult> CancelOnlyAsync() => Coordinator.CancelJobAsync("RMS-1-1", _now, false, "测试");
        public Func<Task>? BeforeService;   // 取放货指令交给网关之前
        /// <summary>界面上点原地取货 / 放货；run = 顺带把时间往前走到做完</summary>
        public async Task<VehicleServiceResult> ServiceByHandAsync(MoveKind kind, bool run = false)
        {
            var t = Coordinator.ServiceByHandAsync(1, () => _gateway.ServiceAsync(1, kind, Car.Cell));
            if (run) await RunUntilAsync(() => t.IsCompleted);
            return await t;
        }
        /// <summary>重发：loaded = 人确认货在车上</summary>
        public Task<(bool Done, string Message)> ResendAsync(bool? loaded) => _bridge.ManualStepAsync(KernelManualAction.ResendJob, "RMS-1-1", loaded);

        private readonly IStationCheckPort? _stations;

        private readonly int _offlineMs;
        public bool RecordsBroken;   // 读不出作业的指令记录
        public Func<DeviceTask, bool>? TaskWriteFails { set => _tasks.Fails = value; }   // 哪些指令状态写不进库
        public Func<DeviceTask, bool>? TaskWriteLate { set => _tasks.Late = value; }   // 哪些报了超时、其实写进去了
        public int TaskClashes => _tasks.Clashes;   // 旧指令还没写完就写新的，被库挡回几次
        public Func<DeviceTask, Task?>? TaskWriteHangs { set => _tasks.Hangs = value; }   // 哪些卡住不返回，给的任务完成时才写进去
        public Func<string, Task?>? KernelHangs;   // 内核哪些写要等一会儿（参数：存储的方法名）
        public bool Silent;   // 断线：车的状态送不上来
        public bool NoProgress => _rt.QueryAsync().Result.Alarms.Any(a => a.Message.Contains("无进展"));

        private readonly Faults? _faults; private readonly JobTable? _jobTable;

        public Site(bool lane = false, bool shelf = false, IStationCheckPort? stations = null, int offlineMs = 60000, Faults? faults = null)
        {
            _faults = faults;
            _jobTable = faults is null ? null : new JobTable(faults);
            _offlineMs = offlineMs;
            _lane = lane;
            _stations = stations;
            CellMeta Meta(int i)
            {
                int x = i % W, y = i / W;
                if (!lane) return new CellMeta(i, x, y, i is Start or End or Empty or Far ? CellType.Cell : CellType.Road);
                if (shelf && i == Shelf) return new CellMeta(i, x, y, CellType.Cell);
                if (i is Outer or Mid or Deep) return new CellMeta(i, x, y, CellType.Cell, EdgeMask.Vertical);
                return new CellMeta(i, x, y, x is >= 4 and <= 6 && y is >= 1 and <= 4 ? CellType.Wall : CellType.Road);
            }
            var map = _map = new SiteMap(W, H, Enumerable.Range(0, W * H).Select(Meta).ToArray(),
                Lanes: lane ? [new Lane(1, 1, [Outer, Mid, Deep], TravelAxis.Cross, DeadEnd: true)] : null,
                Layers: [1], Config: new KernelConfig(AutoRecoverOnReconnect: true));
            var codes = _codes = new CellCodeIndex(Enumerable.Range(0, W * H).Select(i => ($"01-{i % W + 1:D2}-{i / W + 1:D2}", i)));
            Table = new Table(codes) { Faults = faults };
            if (_jobTable is not null) _jobTable.HasOrder = id => id.StartsWith(BusinessBridge.JobPrefix) && long.Parse(id.Split('-')[1]) is var no && Table.Has(no) && Table.JobOf(no) == id;
            var options = new GalaxisOptions { SwapXY = true, DefaultSpacingMm = 1000 };
            var wire = new GalaxisWireMap(map, options);
            var driver = new FourWayVehicleGalaxisDriver(null, null);
            Codec = new GalaxisVehicleCodec(wire, options, _ => driver);
            Car = new CarSim(wire, Other);
            _tasks = new TaskStore(rms => Store.All().FirstOrDefault(j => j.ClaimedBy == rms && JobRules.IsActive(j.Status))?.JobId);
            Build();
        }

        /// <summary>组装后端；车、作业、指令台账、内核存储都在外面，重启后接着用</summary>
        private void Build()
        {
            var (map, codes) = (_map, _codes);
            var model = new FourWayModelAdapter("m");
            _gateway = new TcpVehicleGateway(map, model, Codec, Car, _tasks, _clock, new VehicleGatewayOptions { TimerMs = 2, MailboxWarnDepth = 0, AckTimeoutMs = 3000, OfflineMs = _offlineMs });
            _rt = new SiteRuntime(map, [model], _gateway, _gateway, _clock, SlowKernelStore.Of(_faults is { } f ? FlakyKernelStore.Of(_kernel, f.Hit) : _kernel, name => KernelHangs?.Invoke(name)));
            _gateway.AttachPermitPort(_rt.PermitPort);
            if (_jobTable is not null)
            {
                var jobs = new PersistentJobStore(_jobTable, new KernelOptions { SiteId = "s" });
                jobs.Bind(map);
                jobs.BindClock(_rt.UtcOfTick, _rt.TickOfUtc);
                Store = jobs;
            }
            var d = StrategyConfig.Default(map.ConfigVersion);
            var cfg = d with { Charging = d.Charging with { Enabled = false }, Layer = _lane ? d.Layer with { FreeParkingCells = new Dictionary<int, IReadOnlyList<int>> { [1] = [Park] } } : d.Layer };
            var telemetry = new TelemetryStore();
            long seq = 0;
            _gateway.Telemetry += e => telemetry.Report(e.RmsId, e.BatteryPercent, _clock.UtcNow, Interlocked.Increment(ref seq));
            var builder = new StrategySnapshotBuilder("s", _rt, map, () => cfg, Store, telemetry, [new VehicleProfile(1)], [], () => _clock.UtcNow);
            var moves = new KernelMoveGateway(_rt);
            Coordinator = new DispatchCoordinator("s", cfg, map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, Store, moves, builder,
                Policy = new Recorder(new StrictOrderDispatchPolicy(cfg)), new DefaultChargingPolicy(cfg), () => _clock.UtcNow) { TasksOfJob = id => { _faults?.Hit(); if (RecordsBroken) throw new TimeoutException("测试：读指令记录超时"); return _tasks.LoadByJobAsync(id); }, CheckStations = _stations is not null, OnManualCheck = _rt.RaiseManualCheckAsync, CodeOf = codes.CodeOf };
            _bridge = new BusinessBridge(map, codes, Table, Store, Coordinator, moves, async (r, k, at, c) => { if (BeforeService is { } b) await b(); return await _gateway.ServiceAsync(r, k, at, c); }, async () => (await _rt.QueryAsync()).Vehicles,
                () => _now, () => _clock.UtcNow, new BridgeOptions(), onGoodsChanged: (c, g) => { GoodsChanged.Add((c, g)); return _rt.SetGoodsStateAsync(c, g); }, stations: _stations);
        }

        public async Task StartAsync()
        {
            _gateway.AddVehicle(1);
            await _rt.RecoverAsync();
            await _gateway.RecoverAsync();
            await _rt.RegisterVehicleAsync(1, "m", new Pose(1, Other, TravelAxis.Main));
        }

        public InMemoryKernelStore Kernel => _kernel;
        /// <summary>这张作业哪些行走请求挡着归档：还在已准入，或认领没有关闭记录（同 KernelJobRepository.ArchiveFinishedAsync）</summary>
        public List<string> Unarchivable(string job) => [.. _kernel.MoveRequests.Values.Where(m => m.JobId == job && (m.State == MoveRequestState.Admitted || !_kernel.ClaimFences.ContainsKey((job, m.ClaimVersion ?? 0)))).Select(m => $"{m.RequestId} {m.State}")];

        /// <param name="lose">停机以后、重新起来以前改库里的内容</param>
        public async Task RestartAsync(Action? lose = null)
        {
            await DisposeAsync();
            lose?.Invoke();
            Build();
            _gateway.AddVehicle(1);
            await _rt.RecoverAsync();
            if (_faults is not null) await _rt.SetInitialGoodsStateAsync(Car.Goods);   // 同正式启动：货位有没有货从库里读
            if (Store is PersistentJobStore jobs) await jobs.LoadAsync();
            await _gateway.RecoverAsync();
        }

        /// <summary>等车停稳、报空闲（人工动作的前提）</summary>
        public Task IdleAsync() => RunUntilAsync(() => _rt.QueryAsync().Result.Vehicles[0] is { IdleConfirmed: true, RouteId: null });

        public Task RunAsync(int steps) { int i = 0; return RunUntilAsync(() => i++ >= steps); }

        public async Task RunUntilAsync(Func<bool> done)
        {
            bool ok = false;
            for (int i = 0; i < 600 && !(ok = done()); i++)
            {
                _clock.Advance(500);
                Car.Step();
                if (!Silent) _gateway.PostStatus(1, Codec.Decode(GalaxisCodec.EncodeStatus(Car.Status()))!);
                await Task.Delay(8);
                try { await _rt.PumpAsync(); } catch (Exception) when (_faults is not null) { }   // 正式宿主也是记日志后接着下一拍
                _now = (await _rt.QueryAsync()).NowTick;
                try { await Coordinator.TickAsync(_now); } catch (Exception) when (_faults is not null) { }
                if (!BridgeOff) await _bridge.TickAsync();
            }
            if (!ok && !done())
                throw new InvalidOperationException("没有等到结果：" + string.Join(" / ", Store.All().Select(j => $"{j.JobId} {j.Status} 车{j.ClaimedBy}")) + "；车做完 " + string.Join(",", Car.Done) + $"，回 3 {Car.Rejected} 次；"
                    + string.Join(" / ", Coordinator.AlarmsSnapshot().TakeLast(5).Concat(_bridge.Events.TakeLast(8))));
        }

        public async ValueTask DisposeAsync() { await Coordinator.StopAsync(); await _gateway.DisposeAsync(); await _rt.DisposeAsync(); }
    }

    /// <summary>假车：一拍收到、一拍做完</summary>
    private sealed class CarSim(GalaxisWireMap wire, int cell) : IVehicleLink
    {
        private readonly object _lock = new();
        private GalaxisCodec.Command? _task;
        private int _seq, _no, _result, _cell = cell;
        private bool _cargo;
        public int LoseLoaded;   // 接下来几帧送货途中的行走指令，车没收到
        public bool Raised, SensorBroken, Lazy; public int Rejected;   // Lazy = 手上有指令却报空闲
        public Func<int, bool>? BreakSensor;   // 载货走到这些格时，有货开关开始误报无货
        /// <summary>收到这类指令后先不做（已回"收到"），用来在执行中途断电或重启后端</summary>
        public Func<byte, bool>? Hold;
        public bool Holding { get { lock (_lock) return _task is { } c && Hold?.Invoke(c.TaskType) == true; } }
        public int Cell { get { lock (_lock) return _cell; } }
        /// <summary>最近收到的任务号</summary>
        public int TaskNo { get { lock (_lock) return _no; } }
        /// <summary>断电重启：手上的指令没了，任务号、结果归零</summary>
        public void PowerCycle() { lock (_lock) { _task = null; _no = 0; _result = 0; } }
        /// <summary>托板和货物的读数一起变：true = 托板在上位且有货</summary>
        public void SetCargo(bool on) { lock (_lock) Raised = _cargo = on; }
        /// <summary>人工把车开到某格并把货放下</summary>
        public void PlaceByHand(int cell) { lock (_lock) { _cell = cell; Raised = _cargo = false; Goods.Add(cell); } }
        /// <summary>空车被人开到某格</summary>
        public void PlaceEmpty(int cell) { lock (_lock) _cell = cell; }
        public volatile int Force;   // 车状态字强行报成这个（4 手动、5 故障），0 = 照实报
        public void FinishHeld() { lock (_lock) Finish(); }
        public readonly HashSet<int> Goods = [];
        public readonly List<byte> Done = [];
        public event Action<int, byte[]>? FrameReceived { add { } remove { } }
        public event Action<int>? Disconnected { add { } remove { } }

        public Task SendAsync(int rmsId, byte[] frame, CancellationToken ct = default)
        {
            var c = GalaxisCodec.DecodeCommand(frame)!;
            lock (_lock)
            {
                if (c.TaskNo == 0 || c.TaskNo == _no) return Task.CompletedTask;
                if (_cargo && c.TaskType != Types.Lower && LoseLoaded > 0) { LoseLoaded--; return Task.CompletedTask; }
                bool ok = c.TaskType switch
                {
                    Types.Lift => !Raised && !_cargo && c.HasRack == 0,
                    Types.Lower => Raised && c.HasRack == 1,
                    _ => c.HasRack == (_cargo ? 1 : 0) && Raised == _cargo,
                };
                _no = c.TaskNo;
                if (ok) { _task = c; _result = 1; } else { Rejected++; _result = 3; }
            }
            return Task.CompletedTask;
        }

        public void Step()
        {
            lock (_lock)
            {
                if (_task is { } c && Hold?.Invoke(c.TaskType) != true) Finish();
            }
        }

        private void Finish()
        {
            {
                if (_task is not { } c) return;
                if (Walk && c.TaskType is not (Types.Lift or Types.Lower) && wire.ToCell(c.Ex, c.Ey, c.Ez)!.Value is var end)
                {
                    if (++_dwelt < Dwell) return;
                    _dwelt = 0;
                    int step = Math.Sign(end - _cell) * (end / W == _cell / W ? 1 : W);
                    if (_cell + step != end && end != _cell) { _cell += step; return; }
                }
                if (c.TaskType == Types.Lift) { Raised = true; _cargo = Goods.Remove(_cell); }
                else if (c.TaskType == Types.Lower) { Raised = false; if (_cargo) Goods.Add(_cell); _cargo = false; }
                else { _cell = wire.ToCell(c.Ex, c.Ey, c.Ez)!.Value; SensorBroken |= _cargo && BreakSensor?.Invoke(_cell) == true; }
                Done.Add(c.TaskType);
                _task = null; _result = 0;
            }
        }

        public bool Walk;         // 一格一格走，不一下跳到终点
        public int Dwell = 1;     // Walk 时每格停几帧
        private int _dwelt;
        public readonly Dictionary<int, int> Wrong = [];   // 停在这一格时，条码读成另一格
        public readonly HashSet<int> Blank = [];   // 这些格都扫不到码
        public int Unread = -1;   // 停在这一格时没扫到码，条码报 0
        private uint Seen(int cell) { var (x, y, z) = wire.ToCar(Wrong.GetValueOrDefault(cell, cell)); return GalaxisCodec.Barcode(0, x, y, z); }
        public GalaxisCodec.Status Status()
        {
            lock (_lock)
            {
                var (x, y, z) = wire.ToCar(_cell);
                _seq = _seq % 255 + 1;
                return new(_seq, 1, 1, _no, _result, x, y, z, 0, _cell == Unread || Blank.Contains(_cell) ? 0 : Seen(_cell), Force > 0 ? Force : _task == null || Lazy ? 1 : 2, Raised ? 1 : 0, 0x24, 0,
                    !SensorBroken && (_cargo || (!Raised && Goods.Contains(_cell))) ? 0 : 1, 90, new byte[15], 0, 0);
            }
        }
    }

    /// <summary>假业务表 rms_tasks</summary>
    private sealed class Table(CellCodeIndex codes) : IBusinessTaskPort
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, BusinessTask> _rows = new();   // 桥接在后台写，用例同时在读
        public readonly List<long> Picked = [], Dropped = [], Done = [];
        public readonly List<OpenControl> Controls = [];
        public volatile bool ScanFails;   // 读业务表一直报错
        public Faults? Faults { get; init; }
        private Task Write(Action work) { Faults?.Hit(); work(); Faults?.Hit(); return Task.CompletedTask; }
        public string Code(int cell) => codes.CodeOf(cell)!;
        public string? Remark(long no) => _rows.TryGetValue(no, out var r) ? r.Remark : null;
        public string? End(long no) => _rows.TryGetValue(no, out var r) ? r.EndCell : null;
        public Task<IReadOnlyList<OpenControl>> OpenControlsAsync() => Task.FromResult<IReadOnlyList<OpenControl>>(Controls.ToList());
        public Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items) { foreach (var (no, remark) in items) Set(no, r => r with { Remark = remark }); return Task.CompletedTask; }
        public Func<Task>? OnEnd;              // 业务单改终点之前出的事
        public async Task ChangeEndAsync(BusinessTask t, string endCell) { if (OnEnd is { } on) await on(); Set(t.TaskNo, r => r with { EndCell = endCell }); }
        public int Status(long no) => _rows.TryGetValue(no, out var r) ? r.Status : -1;
        public readonly Dictionary<long, string> Failed = [];
        private readonly System.Collections.Concurrent.ConcurrentDictionary<long, long> _ids = new();   // 任务号 → 最近一张单的主键：同真库，任务号会再用，主键不会
        public string JobOf(long no) => $"RMS-{no}-{_ids.GetValueOrDefault(no, no)}";
        public void Add(long no, int from, int to, int status = 0) => _rows[no] = new(no, no, 3, status, codes.CodeOf(from)!, codes.CodeOf(to)!, "C", 0, DateTime.Now, 0, null) { RowId = _ids.AddOrUpdate(no, no, (_, id) => id + 100000) };
        public void Set(long no, Func<BusinessTask, BusinessTask> change) { if (_rows.TryGetValue(no, out var r)) _rows[no] = change(r); }   // 同真库：行没了就不更新
        public bool Has(long no) => _rows.ContainsKey(no);
        public void Drop(long no) => _rows.TryRemove(no, out _);
        public string? Job(long no) => _rows.TryGetValue(no, out var r) ? r.JobId : null;
        public int Rms(long no) => _rows[no].RmsId;
        public Task<IReadOnlyList<BusinessTask>> ScanAsync() => ScanFails ? throw new TimeoutException("业务表读不到") : Task.FromResult<IReadOnlyList<BusinessTask>>(_rows.Values.ToList());
        public volatile bool BindFails;   // 作业号写不进业务单
        public async Task<bool> BindJobAsync(long no, string jobId) { if (BindFails) return false; await Write(() => Set(no, r => r with { JobId = jobId })); return true; }
        public readonly Dictionary<long, string> DroppedAt = [];   // 放货按哪个终点记的账
        public Func<Task>? BeforeProgress;    // 回写进度之前：让它变慢
        public Func<int, Task>? OnProgress;   // 回写进度时顺带做的事（参数：新状态）
        public async Task<bool> UpdateProgressAsync(long no, int status, int rms, string? remark = null) { if (BeforeProgress is { } b) await b(); Faults?.Hit(); bool can = _rows.TryGetValue(no, out var row) && (row.Status < 600 || status == 0 && row.Status == 600); if (can) Set(no, r => r with { Status = status, RmsId = rms, Remark = remark ?? r.Remark }); await (OnProgress?.Invoke(status) ?? Task.CompletedTask); return can; }
        public readonly List<string> Log = [];   // 回告“开始”成功、放货回写的先后
        public int StartTries;                 // 回告“开始”试了几次
        public Func<int, Task>? OnStart;       // 回告“开始”时出的事（参数：第几次）
        public async Task StartedAsync(BusinessTask t)
        {
            int no = Interlocked.Increment(ref StartTries);
            if (OnStart is { } on) await on(no);
            lock (Log) Log.Add($"开始 {t.TaskNo}");
        }
        public string Written() { lock (Log) return string.Join("，", Log); }
        public Action? OnPicked;               // 起点货位刚回写完、取货还没确认时出的事
        public Task PickedUpAsync(BusinessTask t) => Write(() => { Picked.Add(t.TaskNo); OnPicked?.Invoke(); });
        public Task DroppedAsync(BusinessTask t) => Write(() => { lock (Log) Log.Add($"放货 {t.TaskNo}"); Dropped.Add(t.TaskNo); DroppedAt[t.TaskNo] = t.EndCell!; });
        public Task FailedAsync(BusinessTask t, string reason) { Failed[t.TaskNo] = reason; return Task.CompletedTask; }
        public Task SetCellLoadedAsync(string code, bool loaded) => Task.CompletedTask;
        public bool CrashAfterFinish;   // 业务收尾写完了，后面的没做成（同后端刚好这时断电）
        public async Task FinishAsync(BusinessTask t, int rms) { await Write(() => { _rows.TryRemove(t.TaskNo, out _); Done.Add(t.TaskNo); }); if (CrashAfterFinish) throw new TimeoutException("测试：收尾后断电"); }
        public readonly List<string?> CancelNotes = [];   // 结束取消时业务单上的备注（谁取消的）
        public Task CancelledAsync(BusinessTask t) => Write(() => { CancelNotes.Add(t.Remark); _rows.TryRemove(t.TaskNo, out _); });
    }

    private sealed class Clock : IClock
    {
        private long _ticks = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc).Ticks;
        public DateTime UtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
        public void Advance(int ms) => Interlocked.Add(ref _ticks, ms * TimeSpan.TicksPerMillisecond);
    }

    /// <summary>jobOf：车当前认领的作业；同正式台账，建行时记下作业号</summary>
    private sealed class TaskStore(Func<int, string?> jobOf) : IDeviceTaskStore
    {
        private readonly Dictionary<long, DeviceTask> _rows = [];
        private readonly Dictionary<long, string?> _job = [];
        public Func<DeviceTask, bool>? Fails, Late;   // Fails = 写不进库；Late = 报了超时，其实写进去了
        public Func<DeviceTask, Task?>? Hangs;        // 卡住不返回，给的任务完成时才写进去
        public async Task SaveAsync(DeviceTask t)
        {
            if (Hangs?.Invoke(t) is { } stuck) await stuck;
            await WriteAsync(t);
        }
        private Task WriteAsync(DeviceTask t)
        {
            if (Fails?.Invoke(t) == true) return Task.FromException(new TimeoutException("测试：写指令台账超时"));
            try { Put(t); } catch (Exception ex) { return Task.FromException(ex); }
            return Late?.Invoke(t) == true ? Task.FromException(new TimeoutException("测试：写指令台账超时")) : Task.CompletedTask;
        }
        private void Put(DeviceTask t)
        {
            var job = jobOf(t.RmsId);
            lock (_rows)
            {
                // 同真库的唯一索引 UQ_device_task_active
                if (t.IsActive && _rows.Values.Any(x => x.RmsId == t.RmsId && x.IsActive && x.TaskId != t.TaskId)) { Clashes++; throw new InvalidOperationException("测试：一台车只能有一条在用的指令"); }
                _job.TryAdd(t.TaskId, job);
                _rows[t.TaskId] = t;
            }
        }
        public int Clashes;
        public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.RmsId == rmsId).ToList()); }
        public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.IsActive).ToList()); }
        public Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => _job[t.TaskId] == jobId).OrderByDescending(t => t.TaskId).Take(20).ToList()); }
        public Task ClearAsync() { lock (_rows) _rows.Clear(); return Task.CompletedTask; }
    }
}
