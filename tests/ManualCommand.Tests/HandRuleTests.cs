using System.Reflection;
using Kean.Domain;
using Kean.Domain.Device.Checks;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.CommandHandlers;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel;
using Microsoft.Extensions.Logging.Abstractions;
using Types = Kean.Domain.Device.Vehicles.Galaxis.GalaxisCodec.TaskTypes;

/// <summary>取放货前核对位置、解绑和重新派车、站台检测失败、写库慢时改终点和认领、人工处置互斥。跑真实内核、执行器、业务桥接，车和库是假的</summary>
static partial class PickupTests
{
    private sealed partial class Site
    {
        /// <summary>桥接先不跑：不回写进度，也不发取放货指令</summary>
        public bool BridgeOff;
        /// <summary>作业库每次读写之前先做的事（要用带 Faults 的场地）</summary>
        public Func<Task>? JobWrites { set => _jobTable!.Before = value; }
        public VehicleView Vehicle => _rt.QueryAsync().Result.Vehicles[0];
        public Task<(bool Done, string Message)> UnbindAsync(bool redispatch) => _bridge.ManualStepAsync(KernelManualAction.UnbindJob, "RMS-1-1", redispatch: redispatch);
        /// <summary>取完一次指令记录、又没用上的旧结果</summary>
        public void StaleRecords(string job)
        {
            var reading = (System.Collections.IDictionary)typeof(DispatchCoordinator).GetField("_reading", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Coordinator)!;
            lock (reading) reading[job] = Task.FromResult<IReadOnlyList<DeviceTask>>([]);
        }

        public readonly List<KernelUserOp> Ops = [];                     // 写下的人工操作记录
        public readonly List<string> Order = [];                         // 人工取放货后先写哪边
        public bool CellWriteFails;
        private KernelHost? _host;
        /// <summary>同界面、接口：人工命令走处理程序</summary>
        public async Task<(bool Done, string Message)> HandleAsync(KernelManualCommand command)
        {
            if (_host is null)
            {
                const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var link = new VehicleLinkSession { Link = Car, DeviceNos = new Dictionary<int, int> { [1] = 1 }, OpenAsync = () => Task.CompletedTask, CloseAsync = () => Task.CompletedTask };
                var session = (KernelSession)typeof(KernelSession).GetConstructors(Any).Single().Invoke([KernelMode.Active, new SitePublication(1, 1, _map, _codes, false, []), _rt, _gateway, link, _clock, new MemoryStream(), null]);
                typeof(KernelSession).GetMethod("AttachDispatch", Any)!.Invoke(session, [Coordinator, Store, null, _bridge, null, null]);
                (_host = new KernelHost()).Attach(session);
                _rt.SnapshotPublished += p => { };
            }
            var business = Fake.Of<IBusinessTaskPort>((name, a) =>
            {
                if (name != nameof(IBusinessTaskPort.SetCellLoadedAsync)) return null;
                Order.Add($"写表 内核{(_rt.QueryAsync().Result.LoadedCells!.Contains(Vehicle.LastConfirmed.CellIdx) ? "有" : "无")}货");
                return CellWriteFails ? throw new TimeoutException("测试：货位表写不进") : null;
            });
            var handler = new KernelManualCommandHandler(NullLogger<KernelManualCommandHandler>.Instance, Fake.Of<ICommandBus>((_, _) => null), _host, new KernelOptions { SiteId = "s" },
                Fake.Of<IKernelUserOpLog>((_, a) => { Ops.Add((KernelUserOp)a[0]!); return null; }), business, Fake.Of<IBackgroundWorkUnit<IKernelRuntimeRepository>>((_, _) => null));
            command.Vehicle ??= 1;
            command.Reason ??= "测试";
            await ((MediatR.IRequestHandler<KernelManualCommand>)handler).Handle(command, default);
            return (command.Done, command.Message ?? "");
        }
        public Task<(bool Done, string Message)> HandleAsync(KernelManualAction action) => HandleAsync(new KernelManualCommand { Action = action, Cell = _codes.CodeOf(Other), Layer = 2, BackMm = 10, JobId = "RMS-1-1" });
    }

    private static string? CodeOf(Site s, long no = 1) => s.Table.Has(no) && s.Table.Remark(no) is { } t && t.StartsWith('{') ? System.Text.Json.JsonDocument.Parse(t).RootElement.GetProperty("code").GetString() : null;

    public static async Task HandAsync(Action<bool, string> check)
    {
        // ---------- 站台检测项的默认写法 ----------
        var port = new PortOptions();
        var pick = SendCheck.Parse(StationCheckProvider.RuleOf(port.PickCheck, "12033"), []);
        var drop = SendCheck.Parse(StationCheckProvider.RuleOf(port.DropCheck, "12034"), []);
        check(pick is [{ Kind: 'D', Not: false, Bit: null }, { Kind: 'I' }, { Kind: 'D', Not: false, Byte: 4, Bit: 2 }] && pick.All(t => t.Device == "12033"), $"取货检测：有货、空闲、允许取货 4.2（{port.PickCheck}）");
        check(drop is [{ Kind: 'D', Not: true, Bit: null }, { Kind: 'I' }, { Kind: 'L', Not: true }, { Kind: 'D', Not: false, Byte: 4, Bit: 3 }] && drop.All(t => t.Device == "12034"), $"放货检测：没货、空闲、没有逻辑有货、允许放货 4.3（{port.DropCheck}）");
        check(StationCheckProvider.StateOf([new SendCheck.Failure(pick[2], "")]) == StationState.Busy && StationCheckProvider.StateOf([new SendCheck.Failure(pick[0], ""), new SendCheck.Failure(pick[2], "")]) == StationState.Empty, "取货检测：只是不允许取货 = 设备没准备好；没货仍提示没货");

        static async Task<Site> BeginAsync(int end = End, bool slowable = false, IStationCheckPort? stations = null, bool lane = false, int from = Start)
        {
            var s = new Site(lane: lane, stations: stations, faults: slowable ? new Faults(1) : null, offlineMs: 60000);
            await s.StartAsync();
            s.Car.Goods.Add(from);
            await s.Runtime.SetGoodsStateAsync(from, true);
            s.Table.Add(1, from, end);
            return s;
        }
        // 车断电重启，取货指令没有完成记录：停在取货这一步待人工，货没顶起
        static async Task HeldAtPickAsync(Site s)
        {
            s.Car.Hold = t => t == Types.Lift;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            s.Car.Hold = null;
            await s.IdleAsync();
        }
        const int Out = 7 * W + 10;
        var cases = new List<Func<Task>>();

        // ---------- 取放货前核对车况：故障、手动时不发，被开走了也不发 ----------
        foreach (int force in new[] { 5, 4 })
            foreach (bool toEnd in new[] { false, true })
                foreach (bool moved in new[] { false, true })
                    cases.Add(async () =>
                    {
                        await using var s = await BeginAsync();
                        var (at, type) = toEnd ? (End, Types.Lower) : (Start, Types.Lift);
                        if (toEnd) await s.RunUntilAsync(() => s.Job is { Status: JobStatus.PickedUp });
                        else await s.RunUntilAsync(() => s.Table.Job(1) is not null && s.Table.Status(1) == 1);
                        s.BridgeOff = true;
                        await s.RunUntilAsync(() => s.Car.Cell == at);
                        await s.IdleAsync();
                        s.Car.Force = force;
                        await s.RunAsync(8);
                        if (moved) s.Car.PlaceEmpty(Other);
                        s.BridgeOff = false;
                        await s.RunAsync(40);
                        string? hint = CodeOf(s);
                        bool held = !s.Car.Done.Contains(type) && s.Job is { ClaimedBy: 1, Status: JobStatus.Dispatched or JobStatus.PickedUp };
                        string what = $"到{(toEnd ? "终点" : "起点")}后车{(force == 5 ? "报故障" : "切到手动")}{(moved ? "、又被开走" : "")}";
                        check(held && hint == (moved ? toEnd ? TaskWait.NotAtDropoff : TaskWait.NotAtPickup : TaskWait.NotReady), $"{what}：不{(toEnd ? "放下" : "顶升")}，任务上提示原因，不转人工（{hint}，{s.Job?.Status}）");
                        s.Car.PlaceEmpty(at);
                        s.Car.Force = 0;
                        await s.RunUntilAsync(() => s.Table.Done.Contains(1));
                        check(s.Car.Goods.SetEquals([End]) && s.Car.Rejected == 0, $"{what}，好了、回来了：自动接着做完");
                    });

        // ---------- 取放货前核对车的位置 ----------
        foreach (bool settled in new[] { true, false })   // settled = 停稳、内核按新位置登记过；否则刚报了别的格
        {
            cases.Add(async () =>
            {
                await using var s = await BeginAsync();
                await s.RunUntilAsync(() => s.Table.Job(1) is not null && s.Table.Status(1) == 1);
                s.BridgeOff = true;
                await s.RunUntilAsync(() => s.Car.Cell == Start);
                await s.IdleAsync();
                s.Car.PlaceEmpty(Other);
                if (settled) await s.RunUntilAsync(() => s.Vehicle is { LastConfirmed.CellIdx: Other, IdleConfirmed: true });
                s.BridgeOff = false;
                await s.RunUntilAsync(() => CodeOf(s) == TaskWait.NotAtPickup || s.Car.Done.Contains(Types.Lift));
                await s.RunAsync(30);
                check(!s.Car.Done.Contains(Types.Lift) && CodeOf(s) == TaskWait.NotAtPickup && s.Table.Remark(1)!.Contains("\"rmsId\":1") && s.Table.Remark(1)!.Contains(s.Table.Code(Start)) && s.Job is { Status: JobStatus.Dispatched, ClaimedBy: 1 },
                    $"到起点后被人开走（{(settled ? "已停稳" : "刚开走")}）：不顶升，任务上提示车不在起点，不转人工（{CodeOf(s)}，{s.Job?.Status}）");
                s.Car.PlaceEmpty(Start);
                await s.RunUntilAsync(() => s.Table.Done.Contains(1));
                check(s.Car.Goods.SetEquals([End]) && s.Car.Rejected == 0, "车回到起点：自动接着取货、送到");
            });
            cases.Add(async () =>
            {
                await using var s = await BeginAsync();
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.PickedUp });
                s.BridgeOff = true;
                await s.RunUntilAsync(() => s.Car.Cell == End);
                await s.IdleAsync();
                s.Car.PlaceEmpty(Other);   // 驮着货被开到别处
                if (settled) await s.RunUntilAsync(() => s.Vehicle is { LastConfirmed.CellIdx: Other, IdleConfirmed: true });
                s.BridgeOff = false;
                await s.RunUntilAsync(() => CodeOf(s) == TaskWait.NotAtDropoff || s.Car.Done.Contains(Types.Lower));
                await s.RunAsync(30);
                check(!s.Car.Done.Contains(Types.Lower) && CodeOf(s) == TaskWait.NotAtDropoff && s.Table.Remark(1)!.Contains(s.Table.Code(End)) && s.Job is { Status: JobStatus.PickedUp, ClaimedBy: 1 },
                    $"到终点后被人开走（{(settled ? "已停稳" : "刚开走")}）：不放下，任务上提示车不在终点，不转人工（{CodeOf(s)}，{s.Job?.Status}）");
                s.Car.PlaceEmpty(End);
                await s.RunUntilAsync(() => s.Table.Done.Contains(1));
                check(s.Car.Goods.SetEquals([End]) && s.Table.Dropped.SequenceEqual([1L]), "车回到终点：自动接着放货，只记一次账");
            });
        }

        // ---------- 站台检测出错、业务表读不到：旧结果作废 ----------
        foreach (bool scan in new[] { false, true })
            cases.Add(async () =>
            {
                var station = new Station();
                await using var s = await BeginAsync(Out, stations: station);
                s.Car.Hold = t => t == Types.Lift;
                await s.RunUntilAsync(() => s.Car.Holding);
                await s.RunAsync(6);   // 出口能放的结果已经读到
                if (scan) s.Table.ScanFails = true; else station.Fails = true;
                await s.RunAsync(10);
                s.Car.Hold = null;
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.PickedUp });
                await s.RunAsync(60);
                check(s.Car.Cell != Out && s.Table.Dropped.Count == 0 && s.Coordinator.IsHolding("RMS-1-1"), $"{(scan ? "业务表读不到" : "站台检测出错")}：不凭以前的结果进层间线（车在 {s.Car.Cell}）");
                s.Table.ScanFails = station.Fails = false;
                await s.RunUntilAsync(() => s.Table.Done.Contains(1));
                check(s.Car.Goods.SetEquals([Out]), "检测恢复：接着送完");
            });

        // ---------- 重启后业务表还没读到：不按“没有先后要求”送进通道 ----------
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(Mid, stations: new Station(), lane: true, from: Dock);
            s.Car.Goods.Add(Deep);
            await s.Runtime.SetGoodsStateAsync(Deep, true);
            s.Car.Hold = t => s.Car.Raised && t != Types.Lift;
            await s.RunUntilAsync(() => s.Car.Holding && s.Job is { Status: JobStatus.PickedUp });
            s.Car.Goods.Remove(Deep);
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep)));   // 里侧又要来货
            s.Table.ScanFails = true;
            await s.RestartAsync();
            await s.Runtime.SetGoodsStateAsync(Deep, false);
            s.Car.Hold = null;
            await s.RunAsync(80);
            bool stayed = s.Car.Cell is not (Outer or Mid);
            int at = s.Car.Cell;
            s.Table.ScanFails = false;
            await s.RunUntilAsync(() => s.Car.Cell == Park);
            check(stayed && s.Table.Dropped.Count == 0, $"重启后业务表没读到：驮着货的车不往通道里送（车在 {at}），读到以后去空货位等里侧先放");
        });

        // ---------- 内核不自动解绑搬运单 ----------
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            await HeldAtPickAsync(s);
            check((await s.UnbindAsync(false)).Done && (await s.StepAsync(KernelManualAction.RebindJob)).Done, "取货这一步：解绑后又绑回原来的车");
            await s.RunAsync(60);
            check(s.Job is { Status: JobStatus.ManualRequired, ClaimedBy: 1 }, $"绑回以后还没点重发：车空闲也不自动解绑（{s.Job?.Status} 车{s.Job?.ClaimedBy}）");
            check((await s.ResendAsync(false)).Done, "点重发：重新取货");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]), "重发后：送到终点");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            await s.RunUntilAsync(() => s.Table.Job(1) is not null && s.Table.Status(1) == 1);
            s.BridgeOff = true;
            await s.RunUntilAsync(() => s.Car.Cell == Start);
            s.Car.Goods.Remove(Start);
            s.Car.Raised = true;   // 顶升之前托板被人升起来了，没有顶到货
            s.BridgeOff = false;
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            await s.RunAsync(60);
            check(s.Job is { Status: JobStatus.ManualRequired, ClaimedBy: 1 }, $"取货指令没发出去、转了人工：不自动解绑（{s.Job?.Status} 车{s.Job?.ClaimedBy}）");
            s.Car.Raised = false;
            s.Car.Goods.Add(Start);
            await s.RunAsync(5);
            check((await s.ResendAsync(false)).Done, "人放下托板后：可以重发");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
        });

        // ---------- 等提升机时取消 ----------
        // 只有人点的取消（业务行 900）才去问车能不能不等提升机；车还没停稳时每次读表接着问，直到取消完。人工完成（901）、改车（600）不问
        foreach (int status in new[] { 900, 901, 600 })
            cases.Add(async () =>
            {
                await using var s = await BeginAsync();
                var asked = new List<string>();
                s.Coordinator.DropLiftWait = (rms, job) => { lock (asked) asked.Add($"{rms} {job}"); };
                s.Car.Hold = t => t is not (Types.Lift or Types.Lower);
                await s.RunUntilAsync(() => s.Car.Holding);
                if (status == 900) await s.CancelByHandAsync(); else s.Table.Set(1, r => r with { Status = status });
                await s.RunAsync(40);
                int n = asked.Count;
                check(status == 900 ? n > 1 && asked.All(x => x == "1 RMS-1-1") : n == 0, $"业务行 {status}：{(status == 900 ? "人点的取消，没取消完一直问" : "不是人点的取消，不问")}（{n} 次，{s.Job?.Status}）");
                s.Car.Hold = null;
                if (status != 600) await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Cancelled });
            });

        // ---------- 人工解绑 ----------
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            await HeldAtPickAsync(s);
            var r = await s.UnbindAsync(true);
            check(r.Done && r.Message.Contains("重新派车") && s.Job is { Status: JobStatus.New, ClaimedBy: null }, $"解绑并重新派车：车释放，单子回到待派（{r.Message}）");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]) && s.Job!.ClaimVersion == 2 && s.Table.Picked.Count == 1, "重新派车后：取货送到，只取一次");
        });
        foreach (bool dispatched in new[] { false, true })
            foreach (int status in new[] { 900, 901 })
                cases.Add(async () =>
                {
                    await using var s = await BeginAsync();
                    await HeldAtPickAsync(s);
                    s.Coordinator.DispatchPaused = !dispatched;
                    s.Car.Hold = t => dispatched && t is not (Types.Lift or Types.Lower);
                    s.Car.PlaceEmpty(Other);
                    await s.RunUntilAsync(() => s.Vehicle is { LastConfirmed.CellIdx: Other, IdleConfirmed: true });
                    check((await s.UnbindAsync(true)).Done, "解绑并重新派车");
                    await s.RunUntilAsync(() => s.Job!.Status == (dispatched ? JobStatus.Dispatched : JobStatus.New) && (!dispatched || s.Car.Holding));
                    if (status == 900) await s.CancelByHandAsync(); else s.Table.Set(1, r => r with { Status = 901 });
                    s.Car.Hold = null;
                    await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Cancelled } && !s.Table.Has(1));
                    s.Coordinator.DispatchPaused = false;
                    await s.RunAsync(30);
                    check(!s.Car.Raised && s.Car.Goods.SetEquals([Start]) && s.Job is { Status: JobStatus.Cancelled }, $"重新派车以后{(dispatched ? "已经派了车" : "还没派车")}又点{(status == 900 ? "取消" : "完成")}：单子结束，不再去取");
                });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            await HeldAtPickAsync(s);
            s.Table.BeforeProgress = () => Task.Delay(500);   // 业务表写得慢
            int before = s.Table.Rms(1);
            var r = await s.UnbindAsync(false);
            int after = s.Table.Rms(1);
            s.Table.BeforeProgress = null;
            check(before == 1 && r.Done && after == 0, $"只解绑：报成功时业务行的车号已经是 0（{before} → {after}，{r.Message}）");
            await s.RunAsync(60);
            check(s.Job is { Status: JobStatus.ManualRequired, ClaimedBy: null } && s.Table.Rms(1) == 0, $"只解绑：等人完成或取消，不再派车（{s.Job?.Status} 车{s.Job?.ClaimedBy}）");
            check((await s.UnbindAsync(false)).Done, "已经解绑的再点一次解绑：不报没有车");
            check((await s.UnbindAsync(true)).Done, "已经解绑的又要重新派车：可以");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([End]), "重新派车后：送到");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired, Segment: 2 });
            s.Car.SetCargo(false);
            await s.IdleAsync();
            await s.RunAsync(5);
            var r = await s.UnbindAsync(true);
            check(!r.Done && r.Message.Contains("货已经取走，不能重新派车") && s.Job is { ClaimedBy: 1 }, $"货已经取走：不能重新派车，说明原因（{r.Message}）");
            check((await s.UnbindAsync(false)).Done && s.Table.Rms(1) == 0, "货已经取走：可以只解绑");
        });
        cases.Add(async () =>
        {
            await using var s = new Site(offlineMs: 3000);
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower);
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.Coordinator.HoldForManualAsync("RMS-1-1", 0, "测试", alarm: false);
            var walking = await s.UnbindAsync(false);
            check(!walking.Done && walking.Message.Contains("还没报空闲，请等车停稳") && s.Job is { ClaimedBy: 1 }, $"车正常、还在走：先不解绑（{walking.Message}）");
            s.Car.Hold = null;
            await HeldAtPickAgainAsync();
            s.Silent = true;
            await s.RunUntilAsync(() => s.Vehicle.State == VehicleState.Offline);
            var lost = await s.UnbindAsync(false);
            check(lost.Done && lost.Message.Contains("请现场确认货不在车上"), $"车断线：可以解绑，提醒现场确认（{lost.Message}）");

            async Task HeldAtPickAgainAsync()   // 走到起点停稳，仍是待人工
            {
                await s.RunUntilAsync(() => s.Car.Cell == Start);
                await s.IdleAsync();
            }
        });

        // ---------- 库慢 ----------
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(Outer, slowable: true, lane: true, from: Dock);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised && CodeOf(s) == TaskWait.Hole);
            var free = new TaskCompletionSource();
            s.JobWrites = () => free.Task;
            var changing = s.ChangeEndAsync(Deep);
            await s.RunAsync(5);
            string row = s.Table.End(1)!;
            bool waits = !changing.IsCompleted;
            free.SetResult();
            var r = await changing;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(waits && r.Done && row == s.Table.Code(Outer) && s.Car.Goods.SetEquals([Deep]) && s.Table.DroppedAt[1] == s.Table.Code(Deep), $"改终点时作业还在写库：写成以后业务单跟着改，账记在新终点（{r.Message}；记在 {s.Table.DroppedAt[1]}，货在 {string.Join(",", s.Car.Goods)}）");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(Outer, slowable: true, lane: true, from: Dock);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised && CodeOf(s) == TaskWait.Hole);
            var free = new TaskCompletionSource();
            s.JobWrites = () => free.Task;
            var changing = s.ChangeEndAsync(Deep);
            free.SetException(new TimeoutException("测试：库写不进"));
            check(await changing is { Done: false } no && no.Message.Contains("没写进库"), $"改终点最后没写进库：等到有结果，照实说没改成（{changing.Result.Message}）");
            await s.RunAsync(5);
            s.JobWrites = null;
            await s.RunAsync(20);
            check(s.Job!.Dropoff.CellIdx == Outer && s.Table.End(1) == s.Table.Code(Outer) && s.Car.Cell == Park, $"改终点最后没写进库：作业和业务单都还是原终点（{s.Job.Dropoff.CellIdx}，{s.Table.End(1)}）");
            check((await s.ChangeEndAsync(Deep)).Done, "再改一次：可以");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Table.DroppedAt[1] == s.Table.Code(Deep), "再改一次：账记在新终点");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(Outer, slowable: true, lane: true, from: Dock);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised && CodeOf(s) == TaskWait.Hole);
            s.Table.OnEnd = () => new TaskCompletionSource().Task;   // 业务单一直没写完
            _ = s.ChangeEndAsync(Deep);
            await s.RunUntilAsync(() => s.Job!.Dropoff.CellIdx == Deep);
            await s.RunAsync(3);
            string row = s.Table.End(1)!;
            s.Table.OnEnd = null;
            await s.RestartAsync();
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(row == s.Table.Code(Outer) && s.Car.Goods.SetEquals([Deep]) && s.Table.DroppedAt[1] == s.Table.Code(Deep) && s.GoodsChanged.Contains((Deep, true)) && !s.GoodsChanged.Contains((Outer, true)),
                $"改了终点、业务单还没写就重启：按作业补写，账记在新终点（记在 {s.Table.DroppedAt[1]}，货在 {string.Join(",", s.Car.Goods)}）");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(Outer, slowable: true, lane: true, from: Dock);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised && CodeOf(s) == TaskWait.Hole);
            s.Table.OnEnd = () => throw new TimeoutException("测试：业务单写不进");
            var r = await s.ChangeEndAsync(Deep);
            await s.RunAsync(60);
            bool waits = s.Table.Dropped.Count == 0 && s.Car.Raised;
            s.Table.OnEnd = null;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(r.Done && r.Message.Contains("业务单没写进库") && waits && s.Car.Goods.SetEquals([Deep]) && s.Table.DroppedAt[1] == s.Table.Code(Deep), $"改终点时业务单一直写不进：不放货，写成了再放，账记在新终点（{r.Message}）");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(Mid, slowable: true, lane: true, from: Dock);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised && CodeOf(s) == TaskWait.Hole);
            var free = new TaskCompletionSource();
            s.JobWrites = () => free.Task;
            _ = s.ChangeEndAsync(Outer);
            await s.Runtime.SetGoodsStateAsync(Deep, true);   // 原终点这时能放了
            await s.RunAsync(10);
            free.SetResult();
            await s.RunAsync(40);
            check(s.Car.Cell == Park && s.Table.Dropped.Count == 0 && CodeOf(s) == TaskWait.Hole, $"改终点还在写库、原终点刚好能放了：不往原终点送（车在 {s.Car.Cell}，{CodeOf(s)}）");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(slowable: true);
            var seen = new List<int>();
            var free = new TaskCompletionSource();
            s.Table.OnProgress = status => { seen.Add(status); return Task.CompletedTask; };
            s.Table.OnPicked = () => s.JobWrites = () => free.Task;
            await s.RunUntilAsync(() => s.Table.Picked.Count > 0);
            await s.RunAsync(10);
            int waiting = s.Table.Status(1);
            free.SetResult();
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(waiting == 2 && seen.SkipWhile(x => x < 3).All(x => x >= 3), $"取货确认还在写库：业务进度停在 2，写成后往前走，不倒退（{string.Join("、", seen)}）");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(slowable: true);
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower);
            await s.RunUntilAsync(() => s.Car.Holding && s.Job is { Status: JobStatus.Dispatched });
            s.BridgeOff = true;
            var free = new TaskCompletionSource();
            s.JobWrites = () => free.Task;
            await s.Coordinator.HoldForManualAsync("RMS-1-1", 0, "测试原因");
            free.SetResult();
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            int told = s.Runtime.QueryAsync().Result.Alarms.Count(a => a.Kind == AlarmKind.ManualCheckRequired && a.Message.Contains("测试原因"));
            check(told == 1, $"转人工时库慢：报警不丢（{told} 条）");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(slowable: true);
            await s.RunUntilAsync(() => s.Table.Job(1) is not null);   // 单子已经入池
            s.JobWrites = () => Task.Delay(300);   // 之后每次写库都要 0.3 秒
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Dispatched } || s.Job!.ClaimVersion > 2);
            check(s.Job is { Status: JobStatus.Dispatched } && s.Job.ClaimVersion <= 1, $"每次写库都超过 0.2 秒：照样派出车，不是认领了又放回（{s.Job?.Status}，认领 {s.Job?.ClaimVersion} 次）");
            s.JobWrites = null;
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(slowable: true);
            s.Coordinator.DispatchPaused = true;
            await s.RunUntilAsync(() => s.Table.Job(1) is not null);
            s.JobWrites = () => throw new TimeoutException("测试：库写不进");
            var r = await s.CancelOnlyAsync();
            s.JobWrites = null;
            s.Coordinator.DispatchPaused = false;
            await s.RunAsync(20);
            check(r.State == CancelJobState.Closing && s.Job is { Status: JobStatus.Cancelled, ClaimVersion: 0 }, $"作废那一下没写进库：不派出去，下一拍接着作废（{r.State}，{s.Job?.Status}，派过 {s.Job?.ClaimVersion} 次）");
        });
        cases.Add(async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Table.Add(1, Empty, End);   // 起点没货：顶升完停在取货这一步
            s.BeforeService = () => { s.StaleRecords("RMS-1-1"); return Task.CompletedTask; };
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            var r = await s.CancelOnlyAsync();
            check(r.State == CancelJobState.Rejected && s.Job is { Status: JobStatus.ManualRequired, ClaimedBy: 1 }, $"发取货指令前读的旧记录不再用：取货发过就不能直接取消（{r.State} {r.Reason}）");
        });
        // 取货确认没写成：业务进度停在 2，等作业真的写成已取货才写 3，不会先到 3 又退回 2；也不再顶升一次
        foreach (var (what, slow, restart) in new[] { ("没写进库", false, false), ("写得慢、最后没写成", true, false), ("没写成就断电重启", false, true) })
            cases.Add(async () =>
            {
                await using var s = await BeginAsync(slowable: true);
                var seen = new List<int>();
                bool early = false;
                int tries = 0;
                s.Table.OnProgress = status => { seen.Add(status); early |= status >= 3 && s.Job is not { Segment: 2 }; return Task.CompletedTask; };
                s.Table.OnPicked = () =>
                {
                    if (tries > 0) return;
                    s.JobWrites = async () => { Interlocked.Increment(ref tries); if (slow) await Task.Delay(300); throw new TimeoutException("测试：库写不进"); };
                };
                await s.RunUntilAsync(() => tries >= 6);
                int waiting = s.Table.Status(1);
                if (restart) await s.RestartAsync(() => s.JobWrites = null); else s.JobWrites = null;
                await s.RunUntilAsync(() => s.Table.Done.Contains(1));
                int lifts = s.Car.Done.Count(t => t == Types.Lift);
                check(waiting == 2 && !early && seen.SkipWhile(x => x < 3).All(x => x >= 3) && lifts == 1, $"取货确认{what}：业务进度停在 2，确认写成才往前走，只顶升一次（{string.Join("、", seen)}，顶升 {lifts} 次）");
                if (!slow && !restart) check(s.Events.Count(e => e.StartsWith("取货完成")) == 1 && s.Table.Picked.Count == 1, $"取货确认没写进库：只重做这一步，取货完成只记一次（{s.Events.Count(e => e.StartsWith("取货完成"))} 次）");
            });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync(slowable: true);
            var free = new TaskCompletionSource();
            s.Table.OnPicked = () => s.Table.BeforeProgress = () => free.Task;   // 取完货，进度一直写不进去
            await s.RunUntilAsync(() => s.Job is { Segment: 2 });
            await s.RunAsync(8);
            var planned = typeof(DispatchCoordinator).GetField("_planned", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(s.Coordinator)!;
            var outgoing = (IReadOnlyDictionary<int, PlannedCargo>)planned.GetType().GetProperty("Out")!.GetValue(planned)!;
            check(s.Table.Status(1) == 2 && !outgoing.ContainsKey(Start), $"作业已取货、进度还没写成 3：起点不再算待出库（进度 {s.Table.Status(1)}，待出库 {string.Join("、", outgoing.Keys)}）");
            free.SetResult();
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
        });

        // ---------- 人工处置 ----------
        cases.Add(async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Coordinator.DispatchPaused = true;
            s.Car.Goods.Add(Other);
            await s.IdleAsync();
            s.Car.Hold = t => t == Types.Lift;
            var lift = s.HandleAsync(KernelManualAction.PickUp);
            await s.RunUntilAsync(() => s.Car.Holding);
            foreach (var a in new[] { KernelManualAction.Move, KernelManualAction.MoveToLayer, KernelManualAction.CancelRoute, KernelManualAction.SelfRecover, KernelManualAction.RegisterPosition })
                check(await s.HandleAsync(a) is { Done: false } r && r.Message.Contains("正在原地取放货"), $"车正在原地取货：{a} 被拒并说明");
            var all = await s.HandleAsync(KernelManualAction.RegisterAllPositions);
            check(!all.Message.Contains("登记 1 台") && s.Vehicle.State == VehicleState.Idle, $"车正在原地取货：一键登记跳过它（{all.Message}）");
            s.Car.Hold = null;
            await s.RunUntilAsync(() => lift.IsCompleted);
            check((await lift).Done, "原地取货照常做完：" + (await lift).Message);
            await s.IdleAsync();
            check(await s.HandleAsync(KernelManualAction.CancelRoute) is { Done: true }, "做完以后：照常可以操作");
        });
        cases.Add(async () =>
        {
            await using var s = new Site();
            await s.StartAsync();
            s.Coordinator.DispatchPaused = true;
            s.Car.PlaceEmpty(Start);
            await s.RunUntilAsync(() => s.Vehicle is { LastConfirmed.CellIdx: Start, IdleConfirmed: true });
            s.Car.Goods.Add(Start);
            s.Silent = true;
            await s.RunAsync(8);
            check(s.Vehicle is { State: VehicleState.Idle, IdleConfirmed: false } && await s.HandleAsync(KernelManualAction.PickUp) is { Done: false } no && no.Message.Contains("还没报空闲"), $"车没报空闲：不能人工取货（{s.Vehicle.State}）");
            s.Silent = false;
            await s.IdleAsync();
            async Task<string> DoAsync(KernelManualAction a) { var t = s.HandleAsync(a); await s.RunUntilAsync(() => t.IsCompleted); var r = await t; check(r.Done, $"{a} 做完：{r.Message}"); await s.IdleAsync(); return r.Message; }
            string up = await DoAsync(KernelManualAction.PickUp);        // 账上没货、实际取到了
            string down = await DoAsync(KernelManualAction.DropOff);     // 账上没货，正常
            string up2 = await DoAsync(KernelManualAction.PickUp);       // 账上有货，正常
            await s.Runtime.SetGoodsStateAsync(Start, true);
            string down2 = await DoAsync(KernelManualAction.DropOff);    // 账上有货、又放了一托
            check(up.Contains("请核对这个货位的账") && !down.Contains("请核对") && !up2.Contains("请核对") && down2.Contains("请核对这个货位的账"), $"人工取放货：操作前的账和动作对不上时提示核对（{up} / {down2}）");
            check(s.Order.SequenceEqual(["写表 内核无货", "写表 内核无货", "写表 内核有货", "写表 内核有货"]), $"人工取放货：先写货位表，再告诉内核（{string.Join("、", s.Order)}）");
            s.CellWriteFails = true;
            string failed = await DoAsync(KernelManualAction.PickUp);
            check(failed.Contains("写库失败") && !s.Runtime.QueryAsync().Result.LoadedCells!.Contains(Start), "货位表写不进：照样告诉内核，提示人核对");
        });
        cases.Add(async () =>
        {
            await using var s = await BeginAsync();
            await HeldAtPickAsync(s);
            s.RecordsBroken = true;   // 读指令记录超时
            var r = await s.HandleAsync(KernelManualAction.RebindJob);
            s.RecordsBroken = false;
            var broken = await s.HandleAsync(KernelManualAction.CancelJob);
            s.RecordsBroken = true;
            var thrown = await s.HandleAsync(KernelManualAction.CancelJob);
            check(!r.Done && !broken.Done && !thrown.Done && thrown.Message.Contains("测试：读指令记录超时") && s.Ops.Count == 3 && s.Ops[^1] is { State: "Rejected" }, $"人工命令执行出错：按被拒返回并写明原因，照常记操作（{thrown.Message}）");
        });

        await RunCasesAsync(cases);
    }
}
