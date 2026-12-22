using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Vehicles.Galaxis;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using Kean.Infrastructure.Connection.Kernel.Galaxis;
using Types = Kean.Domain.Device.Vehicles.Galaxis.GalaxisCodec.TaskTypes;

/// <summary>取货全流程：真实内核、车辆网关、Galaxis 编解码、派车执行器、业务桥接；车是假的，校验规则同仿真器（下发载荷、托板和实际载货不一致就回 3）。</summary>
static class PickupTests
{
    private const int W = 12, H = 8, Start = 1 * W + 8, End = 3 * W + 8, Empty = 5 * W + 8, Other = 6 * W + 3, Far = 3 * W + 2;   // Far：送过去要拐弯，送货分两段

    public static async Task RunAsync(Action<bool, string> check)
    {
        await using (var s = new Site())
        {
            GalaxisCodec.Status Beat(int pallet, int rack) => s.Car.Status() with { PalletStatus = pallet, HasRack = rack };
            check(s.Codec.Normalize(Beat(0, 0)).Load == LoadState.Empty, "心跳：托板在低位、上方有货 = 空车停在货下");
            check(s.Codec.Normalize(Beat(1, 0)).Load == LoadState.Loaded && s.Codec.Normalize(Beat(1, 1)).Load == LoadState.Empty, "心跳：托板在上位才按上方有没有货判载货");
            check(s.Codec.Normalize(Beat(2, 0)).Load is null, "心跳：托板异常时载货说不清");

            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Done.IndexOf(Types.Lift) is >= 0 and var up && s.Car.Done.LastIndexOf(Types.Lower) > up && s.Car.Rejected == 0, "起点有货：先顶升再带货走，车没有回 3");
            check(s.Car.Goods.SetEquals([End]) && s.Table.Picked.SequenceEqual([1L]), "起点有货：货送到终点，起点取货回写一次");
        }
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Table.Add(2, Empty, End);
            await s.RunUntilAsync(() => s.Store.Get("RMS-2") is { Status: JobStatus.ManualRequired });
            var j = s.Store.Get("RMS-2")!;
            check(j.ClaimedBy is null && !s.Car.Raised && s.Car.Rejected == 0, "起点没货：空顶后放下托板，车解绑，没有带货行驶");
            check(s.Table.Picked.Count == 0 && s.GoodsChanged.Count == 0, "起点没货：不清起点货位");
            await s.RunUntilAsync(() => s.Table.Failed.TryGetValue(2, out var why) && why.Contains("没有取到货"));
            check(true, "起点没货：原因写给 WMS");
            await s.RunUntilAsync(() => s.Table.Rms(2) == 0);
            check(true, "起点没货：业务行清掉车号，人工可以完成指令组");

            s.Car.Goods.Add(Start);
            s.Table.Add(3, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(3));
            check(s.Car.Rejected == 0, "起点没货：同一台车接着做下一单");
            s.Table.Set(2, r => r with { Status = 901 });   // 人工完成
            await s.RunUntilAsync(() => s.Store.Get("RMS-2")!.Status == JobStatus.Cancelled && !s.Table.Has(2));
            check(true, "起点没货：业务取消后作业作废、业务行删除");
        }
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Coordinator.DispatchPaused = true;
            s.Table.Add(4, Start, End);
            await s.RunUntilAsync(() => s.Store.Get("RMS-4") is not null && s.Table.Job(4) is not null);
            s.Table.Set(4, r => r with { Level = 7 });
            await s.RunUntilAsync(() => s.Store.Get("RMS-4")!.Priority == 7);
            check(s.Store.Get("RMS-4")!.Status == JobStatus.New, "排队中的作业：业务改优先级后按新的排");
            s.Table.Set(4, r => r with { Status = 900 });
            await s.RunUntilAsync(() => !s.Table.Has(4));
            check(s.Store.Get("RMS-4")!.Status == JobStatus.Cancelled && s.Car.Done.Count == 0, "排队中的作业：取消后不再派车");
            s.Table.Add(5, Start, End, status: 900);
            await s.RunUntilAsync(() => !s.Table.Has(5));
            check(s.Store.Get("RMS-5") is null, "还没入池就取消：不建作业，直接删行");
        }
        await StepTestsAsync(check);
    }

    /// <summary>每一步只认指令结果：车断电、传感器不准、后端重启时，已取货的作业停在当前步骤等人，不自动解绑</summary>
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
            await s.RunUntilAsync(() => Held(s, 3));
            check(!s.Table.Done.Contains(1) && s.Car.Raised, "送货途中误报无货：车报任务异常，停在第 3 步等人工，不解绑");
            check(s.Runtime.QueryAsync().Result.Alarms.Any(a => a.Kind == AlarmKind.ManualCheckRequired && a.Message.Contains("RMS-1")), "停在当前步骤：写报警记录");
            await s.IdleAsync();
            check(await s.ResendAsync(true) is { Done: false } r0 && r0.Message.Contains("有货"), "传感器没修好：重发被拒绝");
            s.Car.BreakSensor = null; s.Car.SensorBroken = false;
            await s.RunAsync(60);
            check(Held(s, 3), "传感器恢复后：不自动继续，仍等人工");
            check(await s.ResendAsync(null) is { Done: false } r1 && r1.Message.Contains("确认货"), "没说货在哪：不能重发");
            check((await s.ResendAsync(true)).Done, "修好后：可以重发第 3 步");
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Goods.SetEquals([Far]) && s.Table.Dropped.SequenceEqual([1L]), "重做第 3 步：货送到终点，只回写一次");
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
            await s.RunAsync(60);
            check(Held(s, 3), "载货行驶中车断电重启：车况正常也不自动走");
            check(await s.ResendAsync(false) is { Done: false }, "货明明在车上却说已放下：重发被拒绝");
            s.Car.SetCargo(false); await s.IdleAsync(); await s.RunAsync(5);
            check(await s.ResendAsync(false) is { Done: false } r && r.Message.Contains("不在终点"), "货不在车上、车也不在终点：不能重发");
            s.Car.SetCargo(true); await s.RunAsync(5);
            s.Car.Hold = null;
            check((await s.ResendAsync(true)).Done, "重发第 3 步：从当前位置重新算路");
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
            check(s.Store.Get("RMS-1")!.Status == JobStatus.Completed, "人工确认第 4 步：作业结束");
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
            check(s.Store.Get("RMS-1")!.Status == JobStatus.Completed, "人工送完：作业结束");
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
            check(s.Store.Get("RMS-2") is { Status: JobStatus.New } && s.Runtime.QueryAsync().Result.Alarms.Any(a => a.Kind == AlarmKind.ManualCheckRequired && a.Message.Contains("账上没有货")), "上方的货来历不明：报警，不派新任务");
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
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep), DateTime.Now));   // 里侧的货还在输送线上，没有四向车任务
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
            s.Table.Add(1, Dock, Outer);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised && Code(s) == "lane.inner_empty");
            check(true, "里侧空着、没有任务：不放货，去小黑屋等，提示里侧空着");
            bool Alarmed() => s.Runtime.QueryAsync().Result.Alarms.Any(a => a.Kind == AlarmKind.ManualCheckRequired && a.Message.Contains("RMS-1") && a.Message.Contains("已等待"));
            await s.RunAsync(200);
            check(!Alarmed(), "没到 10 分钟：不报警");
            for (int i = 0; i < 3 && !Alarmed(); i++) await s.RunAsync(500);
            check(Alarmed(), "等了 10 分钟：报警");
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
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep), DateTime.Now));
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
            await s.RunUntilAsync(() => s.Store.Get("RMS-2") is not null);
            s.Coordinator.SetStations(new Dictionary<(string, bool), StationState> { [("RMS-2", true)] = StationState.Ready }, stamp: 0);   // 上一车放货之前读的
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
        await RunCasesAsync(cases);
    }

    private sealed class Station : IStationCheckPort
    {
        public volatile StationState Pick, Drop;
        public volatile TaskCompletionSource? Gate;
        public async Task<IReadOnlyDictionary<StationCheckRequest, StationResult>> CheckAsync(IReadOnlyList<StationCheckRequest> items)
        {
            if (Gate is { } g) await g.Task;
            return items.ToDictionary(x => x, x => new StationResult(x.Drop ? Drop : Pick));
        }
    }

    private static async Task RunCasesAsync(List<Func<Task>> cases)
    {
        var failed = new List<string>();
        await Task.WhenAll(cases.Select(async run => { try { await run(); } catch (Exception ex) { lock (failed) failed.Add(ex.Message); } }));
        if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed));
    }

    private sealed class Site : IAsyncDisposable
    {
        public readonly Table Table; public readonly CarSim Car; public readonly GalaxisVehicleCodec Codec;
        public readonly InMemoryJobStore Store = new("s"); public DispatchCoordinator Coordinator = null!;
        public readonly List<(int, bool)> GoodsChanged = [];
        private readonly Clock _clock = new();
        private readonly TaskStore _tasks; private readonly InMemoryKernelStore _kernel = new();
        private readonly SiteMap _map; private readonly CellCodeIndex _codes;
        private TcpVehicleGateway _gateway = null!; private SiteRuntime _rt = null!; private BusinessBridge _bridge = null!;
        private int _now;
        private readonly bool _lane;
        public Task<(bool Done, string Message)> ChangeEndAsync(int cell) => _bridge.ChangeEndAsync("RMS-1", _codes.CodeOf(cell));
        public SiteRuntime Runtime => _rt;
        public JobRecord? Job => Store.Get("RMS-1");
        public Task<(bool Done, string Message)> StepAsync(KernelManualAction action) => _bridge.ManualStepAsync(action, "RMS-1");
        /// <summary>重发：loaded = 人确认货在车上</summary>
        public Task<(bool Done, string Message)> ResendAsync(bool? loaded) => _bridge.ManualStepAsync(KernelManualAction.ResendJob, "RMS-1", loaded);

        private readonly IStationCheckPort? _stations;

        public Site(bool lane = false, bool shelf = false, IStationCheckPort? stations = null)
        {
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
            Table = new Table(codes);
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
            _gateway = new TcpVehicleGateway(map, model, Codec, Car, _tasks, _clock, new VehicleGatewayOptions { TimerMs = 2, MailboxWarnDepth = 0, AckTimeoutMs = 3000, OfflineMs = 60000 });
            _rt = new SiteRuntime(map, [model], _gateway, _gateway, _clock, _kernel);
            _gateway.AttachPermitPort(_rt.PermitPort);
            var d = StrategyConfig.Default(map.ConfigVersion);
            var cfg = d with { Charging = d.Charging with { Enabled = false }, Layer = _lane ? d.Layer with { FreeParkingCells = new Dictionary<int, IReadOnlyList<int>> { [1] = [Park] } } : d.Layer };
            var telemetry = new TelemetryStore();
            long seq = 0;
            _gateway.Telemetry += e => telemetry.Report(e.RmsId, e.BatteryPercent, _clock.UtcNow, Interlocked.Increment(ref seq));
            var builder = new StrategySnapshotBuilder("s", _rt, map, () => cfg, Store, telemetry, [new VehicleProfile(1)], [], () => _clock.UtcNow, _rt.UtcOfTick(0));
            var moves = new KernelMoveGateway(_rt);
            Coordinator = new DispatchCoordinator("s", cfg, map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, Store, moves, builder,
                new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => _clock.UtcNow) { TasksOfJob = _tasks.LoadByJobAsync, CheckStations = _stations is not null, OnManualCheck = _rt.RaiseManualCheckAsync, CodeOf = codes.CodeOf };
            _bridge = new BusinessBridge(map, codes, Table, Store, Coordinator, moves, (r, k, c) => _gateway.ServiceAsync(r, k, c), async () => (await _rt.QueryAsync()).Vehicles,
                () => _now, () => _clock.UtcNow, new BridgeOptions(), onGoodsChanged: (c, g) => { GoodsChanged.Add((c, g)); return _rt.SetGoodsStateAsync(c, g); }, stations: _stations);
        }

        public async Task StartAsync()
        {
            _gateway.AddVehicle(1);
            await _rt.RecoverAsync();
            await _gateway.RecoverAsync();
            await _rt.RegisterVehicleAsync(1, "m", new Pose(1, Other, TravelAxis.Main));
        }

        public async Task RestartAsync()
        {
            await DisposeAsync();
            Build();
            _gateway.AddVehicle(1);
            await _rt.RecoverAsync();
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
                _gateway.PostStatus(1, Codec.Decode(GalaxisCodec.EncodeStatus(Car.Status()))!);
                await Task.Delay(8);
                await _rt.PumpAsync();
                _now = (await _rt.QueryAsync()).NowTick;
                await Coordinator.TickAsync(_now);
                await _bridge.TickAsync();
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
        public bool Raised, SensorBroken; public int Rejected;
        public Func<int, bool>? BreakSensor;   // 载货走到这些格时，有货开关开始误报无货
        /// <summary>收到这类指令后先不做（已回"收到"），用来在执行中途断电或重启后端</summary>
        public Func<byte, bool>? Hold;
        public bool Holding { get { lock (_lock) return _task is { } c && Hold?.Invoke(c.TaskType) == true; } }
        public int Cell { get { lock (_lock) return _cell; } }
        /// <summary>断电重启：手上的指令没了，任务号、结果归零</summary>
        public void PowerCycle() { lock (_lock) { _task = null; _no = 0; _result = 0; } }
        /// <summary>托板和货物的读数一起变：true = 托板在上位且有货</summary>
        public void SetCargo(bool on) { lock (_lock) Raised = _cargo = on; }
        /// <summary>人工把车开到某格并把货放下</summary>
        public void PlaceByHand(int cell) { lock (_lock) { _cell = cell; Raised = _cargo = false; Goods.Add(cell); } }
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
                if (c.TaskType == Types.Lift) { Raised = true; _cargo = Goods.Remove(_cell); }
                else if (c.TaskType == Types.Lower) { Raised = false; if (_cargo) Goods.Add(_cell); _cargo = false; }
                else { _cell = wire.ToCell(c.Ex, c.Ey, c.Ez)!.Value; SensorBroken |= _cargo && BreakSensor?.Invoke(_cell) == true; }
                Done.Add(c.TaskType);
                _task = null; _result = 0;
            }
        }

        public GalaxisCodec.Status Status()
        {
            lock (_lock)
            {
                var (x, y, z) = wire.ToCar(_cell);
                _seq = _seq % 255 + 1;
                return new(_seq, 1, 1, _no, _result, x, y, z, 0, GalaxisCodec.Barcode(0, x, y, z), _task == null ? 1 : 2, Raised ? 1 : 0, 0x24, 0,
                    !SensorBroken && (_cargo || (!Raised && Goods.Contains(_cell))) ? 0 : 1, 90, new byte[15], 0, 0);
            }
        }
    }

    /// <summary>假业务表 rms_tasks</summary>
    private sealed class Table(CellCodeIndex codes) : IBusinessTaskPort
    {
        private readonly Dictionary<long, BusinessTask> _rows = [];
        public readonly List<long> Picked = [], Dropped = [], Done = [];
        public readonly List<OpenControl> Controls = [];
        public string Code(int cell) => codes.CodeOf(cell)!;
        public string? Remark(long no) => _rows.TryGetValue(no, out var r) ? r.Remark : null;
        public string? End(long no) => _rows.TryGetValue(no, out var r) ? r.EndCell : null;
        public Task<IReadOnlyList<OpenControl>> OpenControlsAsync() => Task.FromResult<IReadOnlyList<OpenControl>>(Controls.ToList());
        public Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items) { foreach (var (no, remark) in items) Set(no, r => r with { Remark = remark }); return Task.CompletedTask; }
        public Task ChangeEndAsync(BusinessTask t, string endCell) { Set(t.TaskNo, r => r with { EndCell = endCell }); return Task.CompletedTask; }
        public int Status(long no) => _rows.TryGetValue(no, out var r) ? r.Status : -1;
        public readonly Dictionary<long, string> Failed = [];
        public void Add(long no, int from, int to, int status = 0) => _rows[no] = new(no, no, 3, status, codes.CodeOf(from)!, codes.CodeOf(to)!, "C", 0, DateTime.Now, 0, null);
        public void Set(long no, Func<BusinessTask, BusinessTask> change) => _rows[no] = change(_rows[no]);
        public bool Has(long no) => _rows.ContainsKey(no);
        public string? Job(long no) => _rows[no].JobId;
        public int Rms(long no) => _rows[no].RmsId;
        public Task<IReadOnlyList<BusinessTask>> ScanAsync() => Task.FromResult<IReadOnlyList<BusinessTask>>(_rows.Values.ToList());
        public Task<bool> BindJobAsync(long no, string jobId) { Set(no, r => r with { JobId = jobId }); return Task.FromResult(true); }
        public Task UpdateProgressAsync(long no, int status, int rms) { Set(no, r => r with { Status = status, RmsId = rms }); return Task.CompletedTask; }
        public Task StartedAsync(BusinessTask t) => Task.CompletedTask;
        public Task PickedUpAsync(BusinessTask t) { Picked.Add(t.TaskNo); return Task.CompletedTask; }
        public Task DroppedAsync(BusinessTask t) { Dropped.Add(t.TaskNo); return Task.CompletedTask; }
        public Task FailedAsync(BusinessTask t, string reason) { Failed[t.TaskNo] = reason; return Task.CompletedTask; }
        public Task SetCellLoadedAsync(string code, bool loaded) => Task.CompletedTask;
        public Task FinishAsync(BusinessTask t, int rms) { _rows.Remove(t.TaskNo); Done.Add(t.TaskNo); return Task.CompletedTask; }
        public Task CancelledAsync(BusinessTask t, string? by = null) { _rows.Remove(t.TaskNo); return Task.CompletedTask; }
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
        public Task SaveAsync(DeviceTask t) { var job = jobOf(t.RmsId); lock (_rows) { _job.TryAdd(t.TaskId, job); _rows[t.TaskId] = t; } return Task.CompletedTask; }
        public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.RmsId == rmsId).ToList()); }
        public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.IsActive).ToList()); }
        public Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => _job[t.TaskId] == jobId).OrderByDescending(t => t.TaskId).Take(20).ToList()); }
        public Task ClearAsync() { lock (_rows) _rows.Clear(); return Task.CompletedTask; }
    }
}
