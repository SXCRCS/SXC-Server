using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Rules;
using Types = Kean.Domain.Device.Vehicles.Galaxis.GalaxisCodec.TaskTypes;

/// <summary>第六轮第 3 轮（下发、位置、取放货）的用例，已并进全套；参数 round6-3 单独跑</summary>
static partial class PickupTests
{
    public static async Task Round63Async(Action<bool, string> check)
    {
        // 起点 Dock、终点 Mid，里侧 Deep 的货还在输送线上：取了货先去小黑屋 Park 等
        static async Task<Site> WaitingOrderAsync(int offlineMs = 60000)
        {
            var s = new Site(lane: true, offlineMs: offlineMs);
            await s.StartAsync();
            s.Car.Goods.Add(Dock);
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep)));
            s.Table.Add(1, Dock, Mid);
            return s;
        }
        static async Task InnerDoneAsync(Site s)
        {
            s.Table.Controls.Clear();
            s.Car.Goods.Add(Deep);
            await s.Runtime.SetGoodsStateAsync(Deep, true);
        }
        static async Task<bool> TryAsync(Site s, Func<bool> done) { try { await s.RunUntilAsync(done); return true; } catch (InvalidOperationException) { return done(); } }
        static string Now(Site s) => $"{s.Job?.Status} 段{s.Job?.Segment}，车在 {s.Car.Cell}，提示 {CodeOf(s)}";
        var cases = new List<Func<Task>>();

        // ---------- 人点了重发，终点还要等：不能又退回待人工 ----------
        cases.Add(async () =>
        {
            await using var s = new Site(lane: true);
            await s.StartAsync();
            s.Car.Goods.UnionWith([Dock, Deep]);
            await s.Runtime.SetGoodsStateAsync(Deep, true);
            s.Table.Add(1, Dock, Mid);
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();   // 驮着货走到一半车断电重启：这条指令没有完成记录
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            s.Car.Hold = null;
            await s.IdleAsync();
            s.Car.Goods.Remove(Deep);
            await s.Runtime.SetGoodsStateAsync(Deep, false);
            s.Table.Controls.Add(new OpenControl(900, "里侧", "站台", s.Table.Code(Deep)));   // 这时终点又要等里侧先放
            await s.RunAsync(5);
            var r = await s.ResendAsync(true);
            await s.RunAsync(40);
            check(r.Done && s.Job is { Status: JobStatus.PickedUp }, $"驮货途中车断电，人核对后点重发，终点还要等里侧：去空货位等，不再转人工（{r.Message}；{Now(s)}）");
        });
        cases.Add(async () =>
        {
            await using var s = await WaitingOrderAsync();
            s.Car.Hold = t => t == Types.Lift;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();   // 取货指令没有完成记录
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            s.Car.Hold = null;
            s.Car.Goods.Remove(Dock);
            s.Car.SetCargo(true);   // 人把货顶起来了
            await s.IdleAsync();
            await s.RunAsync(5);
            var r = await s.ResendAsync(true);
            await s.RunAsync(40);
            check(r.Done && s.Job is { Status: JobStatus.PickedUp }, $"取货时车断电，人确认货已在车上，终点还要等里侧：去空货位等，不再转人工（{r.Message}；{Now(s)}）");
        });

        // 人点重发只管之前的指令：重发以后新发的又没做完，还是要人看
        cases.Add(async () =>
        {
            await using var s = await WaitingOrderAsync();
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            await s.IdleAsync();
            var r = await s.ResendAsync(true);
            await s.RunUntilAsync(() => s.Car.Holding);   // 重发以后新发的指令
            await s.RunAsync(5);
            bool going = s.Job is { Status: JobStatus.PickedUp };
            s.Car.PowerCycle();
            bool held = await TryAsync(s, () => s.Job is { Status: JobStatus.ManualRequired });
            check(r.Done && going && held, $"人点重发后新发的指令又断电没做完：再转人工（{r.Message}；{Now(s)}）");
        });
        // 有货开关恢复后自动接着走的，没有人到现场看过：停的位置照样核对
        cases.Add(async () =>
        {
            await using var s = await WaitingOrderAsync();
            s.Car.SensorBroken = true;
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
            await s.IdleAsync();
            s.Car.SensorBroken = false;
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.PickedUp });
            s.Car.PlaceEmpty(Other);   // 驮着货被人挪到别的格
            bool held = await TryAsync(s, () => s.Job is { Status: JobStatus.ManualRequired });
            check(held, $"有货开关恢复后自动接着走，车却不在取货的格：转人工，不当成人核对过（{Now(s)}）");
        });

        // ---------- 去空货位等的路上，指令没做完（车断电重启） ----------
        cases.Add(async () =>
        {
            await using var s = await WaitingOrderAsync();
            s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
            await s.RunUntilAsync(() => s.Car.Holding);
            await s.RunAsync(5);
            s.Car.PowerCycle();
            s.Car.Hold = null;
            await s.RunAsync(240);   // 2 分钟
            check(s.Car.Cell == Park || s.Job is { Status: JobStatus.ManualRequired }, $"去空货位的路上车断电重启，2 分钟后：接着去空货位，或者转人工，不停在轨道上没人管（{Now(s)}，车 {s.Vehicle.State}）");
        });

        // ---------- 驮着货等的时候短暂出故障、切手动、误读 ----------
        foreach (int force in new[] { 5, 4 })
            foreach (bool going in new[] { false, true })
                cases.Add(async () =>
                {
                    await using var s = await WaitingOrderAsync();
                    if (going) { s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised; await s.RunUntilAsync(() => s.Car.Holding); }
                    else { await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised); await s.IdleAsync(); }
                    await s.RunAsync(5);
                    s.Car.Force = force;
                    await s.RunAsync(8);
                    string? hint = CodeOf(s);
                    s.Car.Force = 0;
                    s.Car.Hold = null;
                    await TryAsync(s, () => CodeOf(s) == TaskWait.Inner);
                    check(hint == TaskWait.NotReady && CodeOf(s) == TaskWait.Inner, $"驮着货等的车{(force == 5 ? "报故障" : "在手动")}期间，任务上写车的原因，好了又写在等谁（{hint} → {CodeOf(s)}）");
                    await InnerDoneAsync(s);
                    bool done = await TryAsync(s, () => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
                    check(done && s.Table.Done.Contains(1), $"驮着货{(going ? "去空货位的路上" : "在空货位等")}，{(force == 5 ? "报了 4 秒故障又好了" : "被切了 4 秒手动又切回来")}：自动接着送（{Now(s)}）");
                });
        // 对照：不用等、正在送货的路上，同样的故障
        foreach (int force in new[] { 5, 4 })
            cases.Add(async () =>
            {
                await using var s = new Site(lane: true);
                await s.StartAsync();
                s.Car.Goods.UnionWith([Dock, Deep]);
                await s.Runtime.SetGoodsStateAsync(Deep, true);
                s.Table.Add(1, Dock, Mid);
                s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised;
                await s.RunUntilAsync(() => s.Car.Holding);
                await s.RunAsync(5);
                s.Car.Force = force;
                await s.RunAsync(8);
                s.Car.Force = 0;
                s.Car.Hold = null;
                bool done = await TryAsync(s, () => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
                check(done && s.Table.Done.Contains(1), $"对照：正在送货的路上，{(force == 5 ? "报了 4 秒故障又好了" : "被切了 4 秒手动又切回来")}：自动接着送（{Now(s)}）");
            });
        cases.Add(async () =>
        {
            await using var s = await WaitingOrderAsync();
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised);
            await s.IdleAsync();
            s.Car.Wrong[Park] = Other;
            await s.RunAsync(1);
            s.Car.Wrong.Clear();
            await InnerDoneAsync(s);
            bool done = await TryAsync(s, () => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            check(done && s.Table.Done.Contains(1), $"驮着货在空货位等，格码读错一次：自动接着送（{Now(s)}）");
        });
        cases.Add(async () =>
        {
            await using var s = await WaitingOrderAsync(offlineMs: 3000);
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised);
            await s.IdleAsync();
            s.Silent = true;
            await s.RunAsync(20);
            string? hint = CodeOf(s);
            s.Silent = false;
            await InnerDoneAsync(s);
            bool done = await TryAsync(s, () => s.Table.Done.Contains(1) || s.Job is { Status: JobStatus.ManualRequired });
            check(hint == TaskWait.CarOffline && done && s.Table.Done.Contains(1), $"驮着货等的车断线：任务上写断线，连上后自动接着送（{hint}；{Now(s)}）");
        });
        // 人停用的车照旧转人工，才能解绑
        cases.Add(async () =>
        {
            await using var s = await WaitingOrderAsync();
            await s.RunUntilAsync(() => s.Car.Cell == Park && s.Car.Raised);
            await s.IdleAsync();
            await s.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(1, "测试"));
            bool held = await TryAsync(s, () => s.Job is { Status: JobStatus.ManualRequired });
            check(held, $"驮着货等的车被人停用：转人工，可以解绑（{Now(s)}）");
        });

        // ---------- 做这一单的车自己断线、被停用：任务上要写明 ----------
        foreach (bool loaded in new[] { false, true })
            foreach (bool disabled in new[] { false, true })
                cases.Add(async () =>
                {
                    await using var s = new Site(lane: true, offlineMs: 3000);
                    await s.StartAsync();
                    s.Car.Goods.UnionWith([Dock, Deep]);
                    await s.Runtime.SetGoodsStateAsync(Deep, true);
                    s.Table.Add(1, Dock, Mid);
                    s.Car.Hold = t => t is not (Types.Lift or Types.Lower) && s.Car.Raised == loaded;
                    await s.RunUntilAsync(() => s.Car.Holding);
                    await s.RunAsync(5);
                    if (disabled) await s.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(1, "测试")); else s.Silent = true;
                    await s.RunAsync(30);
                    check(CodeOf(s) == (disabled ? TaskWait.CarMaintenance : TaskWait.CarOffline), $"{(loaded ? "送货" : "去取货")}的路上车{(disabled ? "被停用" : "断线")}：任务上写明原因（{s.Vehicle.State}；{Now(s)}）");
                });

        await RunCasesAsync(cases);
    }
}
