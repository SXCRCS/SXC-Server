using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using System.Text.Json;

/// <summary>
/// 车辆执行器的规则：真实网关和执行器，车、提升机、台账、许可都是假的，一帧一帧手动报。
/// 地图 2 层，每层 8 × 4；提升机在 (0,0)，层间线是 (1,0)、(2,0)
/// </summary>
static class ExecutorRuleTests
{
    private static int G(int layer, int x, int y) => (layer - 1) * 32 + y * 8 + x;
    private static readonly (int, int, int)[] Ride = [(1, 4, 0), (1, 3, 0), (1, 2, 0), (1, 1, 0), (1, 0, 0), (2, 0, 0), (2, 1, 0), (2, 2, 0), (2, 3, 0)];
    private static readonly (int, int, int)[] Line = [(1, 1, 1), (1, 2, 1), (1, 3, 1), (1, 4, 1), (1, 5, 1), (1, 6, 1), (1, 7, 1)];

    public static async Task RunAsync(Action<bool, string> check)
    {
        await LedgerAsync(check);
        await PositionAsync(check);
        await LiftAsync(check);
        await SendAsync(check);
        await StartPointAsync(check);
        await CancelStopAsync(check);
    }

    /// <summary>R9-05 取消时停的格不能停车（层间线口对着的格）：走到已放行的下一个能停的格再结束</summary>
    public static async Task CancelStopAsync(Action<bool, string> check)
    {
        (int, int, int)[] turn = [(1, 5, 1), (1, 4, 1), (1, 3, 1), (1, 3, 2), (1, 3, 3)];
        async Task<(string Ends, bool Done)> CancelAsync(int granted, CancelMode mode, (int, int, int)[] path, int noStop, bool slow = false)
        {
            await using var r = await Rig.StartAsync(G(path[0].Item1, path[0].Item2, path[0].Item3), x => { x.NoStop = noStop; x.Granted = granted; });
            await r.DispatchAsync("A", path);
            if (slow)
            {
                // 停在拐角，下一条指令正在写库时取消
                var gate = new TaskCompletionSource();
                r.Slow = t => t.Status == DeviceTaskStatus.Sent && t.FromCell == noStop ? gate.Task : null;
                await r.DriveAsync();
                await r.Gateway.CancelRouteAsync(1, mode);
                gate.SetResult();
                await r.FlushAsync();
            }
            else await r.Gateway.CancelRouteAsync(1, mode);
            for (int i = 0, n = slow ? 1 : 0; i < 12 && !r.Has("A Cancelled"); i++)
                if (r.Sent.Count > n) { n = r.Sent.Count; await r.DriveAsync(); } else await r.FrameAsync(r.Sent[^1].ToCell, r.Sent[^1].TaskNo, tick: true);
            return (string.Join("、", r.Sent.Select(c => $"{c.ToCell % 8},{c.ToCell % 32 / 8}")), r.Has("A Cancelled"));
        }
        int corner = G(1, 3, 1);
        var a = await CancelAsync(int.MaxValue, CancelMode.FinishCurrentSegment, turn, corner);
        check(a == ("3,1、3,2", true), $"取消时要在口对着的格拐弯：多走一格，到能停的格再结束（{a}）");
        a = await CancelAsync(int.MaxValue, CancelMode.FinishCurrentSegment, turn, corner, slow: true);
        check(a == ("3,1、3,2", true), $"停在口对着的格、下一条正在写库时取消：照样开走再结束（{a}）");
        a = await CancelAsync(2, CancelMode.FinishCurrentSegment, turn, corner);
        check(a == ("3,1", true), $"前面没放行：不多要放行，就在那里结束（{a}）");
        a = await CancelAsync(int.MaxValue, CancelMode.Immediate, turn, corner);
        check(a == ("3,1", true), $"内核已经收掉路线的取消：不再往前走（{a}）");
        a = await CancelAsync(int.MaxValue, CancelMode.FinishCurrentSegment, turn, G(1, 7, 3));
        check(a == ("3,1", true), $"停的格能停车：走完手上这段就结束（{a}）");
        a = await CancelAsync(int.MaxValue, CancelMode.FinishCurrentSegment, [(1, 3, 2), (1, 3, 1), (1, 3, 0), (1, 2, 0), (1, 1, 0), (1, 0, 0), (2, 0, 0), (2, 1, 0)], G(1, 3, 0));
        check(a == ("3,0", true), $"再往前就要进层间线：不进去，就在口外结束（{a}）");
    }

    /// <summary>发每条指令前核对：车在手动、报着故障，或停着等的时候被开走了，都不发；好了、回来了自动接着发</summary>
    public static async Task StartPointAsync(Action<bool, string> check)
    {
        (int, int, int)[] turn = [(1, 1, 1), (1, 2, 1), (1, 3, 1), (1, 3, 2), (1, 3, 3)];
        static async Task Stay(Rig r, int cell, VehicleRunState run = VehicleRunState.Ready, int frames = 4)
        {
            for (int i = 0; i < frames; i++) await r.FrameAsync(cell, r.Sent.Count == 0 ? 0 : r.Sent[^1].TaskNo, run: run, tick: true);
        }
        foreach (var run in new[] { VehicleRunState.Fault, VehicleRunState.Manual })
        {
            await using (var r = await Rig.StartAsync(G(1, 1, 1)))
            {
                await r.DispatchAsync("A", turn);
                await Stay(r, G(1, 3, 1), run);
                bool held = r.Sent.Count == 1;
                await Stay(r, G(1, 3, 1));
                check(held && r.Sent.Count == 2 && r.Sent[1].FromCell == G(1, 3, 1) && r.Active.Count == 1 && r.Clashes == 0, $"第一段走完时车 {run}：第二段不发，好了自动接着发（发了 {r.Sent.Count} 条）");
            }
            await using (var r = await Rig.StartAsync(G(1, 1, 1)))
            {
                await Stay(r, G(1, 1, 1), run);
                var res = await r.Gateway.ServiceAsync(1, MoveKind.PickUp, G(1, 1, 1), 1);
                check(!res.Ok && !res.NeedManual && r.Sent.Count == 0 && r.Rows.Count == 0, $"车 {run}：不发取货，不算做失败（{res.Reason}）");
            }
            // 换层到位、该设坐标时
            await using (var r = await Rig.StartAsync(G(1, 4, 0)))
            {
                r.Exit = new TaskCompletionSource<LiftStepResult>();
                await r.DispatchAsync("A", Ride);
                await r.RunAsync(() => r.Calls.Contains("写5送车"));
                await Stay(r, G(1, 0, 0), run);
                int n = r.Sent.Count;
                r.Exit.SetResult(new LiftStepResult(true));
                await Task.Delay(50);
                await Stay(r, G(1, 0, 0), run);
                bool held = r.Sent.Count == n && r.Active.Count == 1;
                await r.FrameAsync(G(1, 0, 0), r.Sent[^1].TaskNo, tick: true);
                bool set = r.Sent.Count == n + 1 && r.Sent[^1].Kind == VehicleCommandKind.SetPosition && r.Active.Count == 1 && r.Clashes == 0;
                await r.RunAsync(() => r.Has("A Completed") && r.Calls.Contains("删组"));
                check(held && set, $"换层到位时车 {run}：设坐标先不发，好了接着发同一条，照常做完（{r.Text}）");
            }
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            r.Granted = 2;
            await r.DispatchAsync("A", turn);
            await Stay(r, G(1, 3, 1));
            await Stay(r, G(1, 6, 1));
            r.Push("A", 4);
            await Stay(r, G(1, 6, 1));
            bool held = r.Sent.Count == 1;
            await Stay(r, G(1, 3, 1));
            check(held && r.Sent.Count == 2, $"等放行时被开走：放行来了也不发，回到起点自动接着发（发了 {r.Sent.Count} 条）");
        }
        // 写库这一会儿车被开走：没发过的撤回，不算没回执，回来再发
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            await r.DispatchAsync("A", turn);
            var gate = new TaskCompletionSource();
            r.Slow = t => t is { Seq: 2, Status: DeviceTaskStatus.Sent } ? gate.Task : null;
            await Stay(r, G(1, 3, 1));
            await Stay(r, G(1, 6, 1));
            r.Slow = null;
            gate.SetResult();
            await Stay(r, G(1, 6, 1), frames: 60);   // 半分钟，够原来补发 3 次再报故障
            bool held = r.Sent.Count == 1 && r.Faults.Count == 0 && r.Active.Count == 0 && r.Rows.Values.Any(t => t is { Seq: 2, NeverSent: true });
            await Stay(r, G(1, 3, 1));
            check(held && r.Sent.Count == 2 && r.Active.Count == 1 && r.Clashes == 0, $"写库时车被开走：指令没发，撤回，不报故障；回到起点再发（发了 {r.Sent.Count} 条，故障 {r.Faults.Count} 条）");
        }
        // 写库这一会儿车报故障（R8-01）：撤回的那条在库里占着序号，好了以后发的要用下一个，不然一直写不进
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            await r.DispatchAsync("A", turn);
            var gate = new TaskCompletionSource();
            r.Slow = t => t is { Seq: 2, Status: DeviceTaskStatus.Sent } ? gate.Task : null;
            await Stay(r, G(1, 3, 1));
            await Stay(r, G(1, 3, 1), VehicleRunState.Fault);
            r.Slow = null;
            gate.SetResult();
            await Stay(r, G(1, 3, 1), VehicleRunState.Fault);
            bool held = r.Sent.Count == 1;
            await Stay(r, G(1, 3, 1), frames: 12);
            check(held && r.Sent.Count == 2 && r.Active.Count == 1 && r.Clashes == 0, $"写库时车报故障：指令撤回，好了马上接着发，写得进库（发了 {r.Sent.Count} 条，写不进 {r.Clashes} 次）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            var gate = new TaskCompletionSource();
            r.Slow = _ => gate.Task;
            var pick = r.Gateway.ServiceAsync(1, MoveKind.PickUp, G(1, 1, 1), 1);
            await Stay(r, G(1, 6, 1));
            r.Slow = null;
            gate.SetResult();
            await Stay(r, G(1, 6, 1));
            var res = await pick;
            check(!res.Ok && !res.NeedManual && r.Sent.Count == 0 && r.Active.Count == 0 && r.Rows.Values.All(t => !t.IsServiceOf(DeviceTaskKind.PickUp, 1)), $"写取货指令时车被开走：没发，撤回，不转人工，也不算下发过（{res.Reason}）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            var gate = new TaskCompletionSource();
            var drop = r.Gateway.ServiceAsync(1, MoveKind.DropOff, G(1, 1, 1), 1);
            await r.FlushAsync();
            r.Slow = t => t.Status == DeviceTaskStatus.Completed ? gate.Task : null;
            await Stay(r, G(1, 1, 1));
            bool early = drop.IsCompleted;
            gate.SetResult();
            await Stay(r, G(1, 1, 1));
            check(r.Sent.Count == 1 && !early && drop.IsCompleted && (await drop).Ok, $"放货做完：台账写成“完成”以后才告诉业务（写成前交回了没有：{early}）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            r.Fails = t => t.Seq == 2;
            await r.DispatchAsync("A", turn);
            await Stay(r, G(1, 3, 1));
            await Stay(r, G(1, 6, 1), frames: 2);
            r.Fails = null;
            await Stay(r, G(1, 6, 1), frames: 12);
            bool held = r.Sent.Count == 1;
            await Stay(r, G(1, 3, 1));
            check(held && r.Sent.Count == 2 && r.Active.Count == 1 && r.Clashes == 0, $"等写库时被开走：写库好了也不发，回到起点接着发（发了 {r.Sent.Count} 条）");
        }
        await using (var r = await Rig.StartAsync(G(1, 4, 0)))
        {
            r.Entry = new TaskCompletionSource<LiftStepResult>();
            await r.DispatchAsync("A", Ride);
            await r.FlushAsync();
            await r.DriveAsync();
            await Stay(r, G(1, 1, 0));
            int n = r.Sent.Count;
            await Stay(r, G(1, 3, 0));
            r.Entry.SetResult(new LiftStepResult(true));
            await Task.Delay(50);
            await Stay(r, G(1, 3, 0));
            bool held = r.Sent.Count == n && !r.Calls.Contains("写5送车");
            await Stay(r, G(1, 1, 0));
            check(held && r.Sent.Count == n + 1 && r.Sent[^1].ToCell == G(1, 0, 0), $"在层间线等进提升机时被开走：允许进车了也不发，回到层间线才发（{r.Text}）");
        }
        // 没收到回执的：车不在起点了不补发，也不会一直等，照样按没回执收尾
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            await r.DispatchAsync("A", turn);
            for (int i = 0; i < 60; i++) await r.FrameAsync(G(1, 6, 3), tick: true);   // 报 0 号：没收到这条
            check(r.Sent.Count == 1 && r.Faults.Count(f => f.Code == "SendUnknown") == 1, $"没收到回执、车已被开走：不再补发，次数用完报一次故障（发了 {r.Sent.Count} 次，故障 {string.Join(",", r.Faults.Select(f => f.Code))}）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            var res = await r.Gateway.ServiceAsync(1, MoveKind.PickUp, G(1, 2, 1), 1);
            check(!res.Ok && !res.NeedManual && r.Sent.Count == 0, $"车不在取货起点：执行器也不发（{res.Reason}）");
        }
    }

    /// <summary>设备任务台账：一台车只能有一条在用的指令，写库结果不明的、重启前留下的都不能把它一直占住</summary>
    private static async Task LedgerAsync(Action<bool, string> check)
    {
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            r.Granted = 2;
            r.Late = t => t.ToStep == 2;
            await r.DispatchAsync("A", Line);
            r.Late = null;
            r.Push("A", 5);   // 重试之前许可又往前给了
            r.Advance(3000);
            await r.FrameAsync(G(1, 1, 1));
            check(r.Sent.Count == 1 && r.Sent[0].ToCell == G(1, 6, 1) && r.Clashes == 0 && r.Active.Count == 1, $"指令写库报超时、其实写进了，许可又变长：沿用原来那条重写再发（发了 {r.Sent.Count} 条，撞了 {r.Clashes} 次）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            r.Late = _ => true;
            await r.DispatchAsync("A", Line);
            r.Late = null;
            await r.Gateway.CancelRouteAsync(1, CancelMode.FinishCurrentSegment);
            await r.DispatchAsync("B", Line[..4]);
            r.Advance(3000);
            for (int i = 0; i < 5; i++) await r.FrameAsync(G(1, 1, 1), tick: i > 0);
            check(r.Sent.Count == 1 && r.Sent[0].ToCell == G(1, 4, 1) && r.Clashes == 0 && r.Active.Count == 1, $"指令写库报超时、其实写进了，路线又换了：先把旧的记取消，再发新的（发了 {r.Sent.Count} 条，撞了 {r.Clashes} 次）");
        }
        foreach (bool lift in new[] { false, true })
            await using (var r = await Rig.StartAsync(G(1, 4, 1), x =>
            {
                x.Rows[7] = new DeviceTask(7, 1, "OLD", 1, DeviceTaskKind.Straight, 0, 1, G(1, 4, 1), G(1, 5, 1), TravelAxis.Main, DeviceTaskStatus.Accepted, x.UtcNow, WireTaskNo: 7);
                if (lift) x.Open.Add(new LiftOpenGroup(1, 1, 1, 2, new LiftTaskGroup(900, 11, 12), [LiftStepState.Running, LiftStepState.Waiting, LiftStepState.Waiting, LiftStepState.Waiting], 1));
            }, no: 7, result: VehicleTaskResult.Received))
            {
                for (int i = 0; i < 90; i++) await r.FrameAsync(G(1, 4, 1), 7, VehicleTaskResult.Received);
                int told = r.Faults.Count(f => f.Code == "RecoverMismatch");
                for (int i = 0; i < 6; i++) await r.FrameAsync(G(1, 4, 1));   // 车断电重启：手上的指令没了
                if (!lift)
                {
                    bool idle = r.Idles.LastOrDefault() is { Clean: false };
                    await r.Gateway.InvalidateCommandsAsync(1, "X", false);   // 内核收到空闲后做的：作废、登记
                    for (int i = 0; i < 6; i++) await r.FrameAsync(G(1, 4, 1));
                    await r.DispatchAsync("B", (1, 4, 1), (1, 5, 1));
                    check(told == 1 && idle && r.Invalidated.SequenceEqual([true]) && r.Active.Count == 1 && r.Sent.Count == 1, $"重启对账超时：报一次故障，车空闲后旧指令记取消，新指令照常发（报了 {told} 次，在用 {r.Active.Count} 条，发了 {r.Sent.Count} 条）");
                }
                else check(told == 1 && r.Active.Count == 0 && r.Resumes.Count > 0, $"重启对账超时、又有没接上的换层：车空闲后旧指令记取消，接着换层（报了 {told} 次，在用 {r.Active.Count} 条，请重新算路 {r.Resumes.Count} 次）");
            }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            await r.DispatchAsync("A", Line);
            int no = r.Sent[0].TaskNo;
            for (int i = 0; i < 200; i++) await r.FrameAsync(G(1, 1, 1), no, VehicleTaskResult.Received, tick: true);
            int told = r.Faults.Count(f => f.Code == "NoProgress");
            check(told == 1 && r.Active.Single().Status == DeviceTaskStatus.Unknown, $"车回了收到却一直不动：只报一次没进展，不会隔一会儿又报（100 秒报了 {told} 次）");
            await r.FrameAsync(G(1, 2, 1), no, VehicleTaskResult.Received, VehicleRunState.Busy, true);
            check(r.Active.Single().Status == DeviceTaskStatus.Accepted, "后来又走起来了：指令改回执行中");
            await r.DriveAsync();
            check(r.Has("A Completed") && r.Active.Count == 0, "走完了照常记完成");
        }
    }

    /// <summary>行驶途中读到的格：多半是误读的先不报，以下次为准</summary>
    private static async Task PositionAsync(Action<bool, string> check)
    {
        Task Moving(Rig r, int cell) => r.FrameAsync(cell, r.Sent[^1].TaskNo, VehicleTaskResult.Received, VehicleRunState.Busy, true);
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            await r.DispatchAsync("A", (1, 1, 1), (1, 2, 1), (1, 3, 1), (1, 3, 2), (1, 3, 3));
            r.Push("A", 4);   // 拐过去的那一段也放行了，指令还没发给车
            await Moving(r, G(1, 3, 3));
            await Moving(r, G(1, 3, 2));
            bool quiet = r.Seen == "";
            await Moving(r, G(1, 2, 1));
            check(quiet && r.Seen == "2,1", $"读到本段终点以后的格（那一段还没发给车），不报，以下次为准（{r.Seen}）");
            await r.DriveAsync();
            await r.DriveAsync();
            check(r.Has("A Completed") && r.Seen == "2,1 3,1 3,2 3,3", $"后面照常一格格报完（{r.Seen}）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            await r.DispatchAsync("A", Line);
            await Moving(r, G(1, 6, 1));
            string first = r.Seen;
            await Moving(r, G(1, 2, 1));
            check(first == "" && r.Seen == "2,1", $"一下往前跳了好几格、下一帧又回来：是误读，不补报（{first}；{r.Seen}）");
            await Moving(r, G(1, 4, 1));
            check(r.Seen == "2,1 3,1 4,1", $"隔一格的漏扫：当场补上（{r.Seen}）");
            await Moving(r, G(1, 7, 1));
            string jump = r.Seen;
            await Moving(r, G(1, 7, 1));
            check(jump == "2,1 3,1 4,1" && r.Seen.EndsWith("5,1 6,1 7,1"), $"连漏 2 格：再读到一次才认，中间的一起补上（{jump}；{r.Seen}）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            await r.DispatchAsync("A", Line);
            await Moving(r, G(1, 5, 1));
            await Moving(r, G(1, 6, 1));
            check(r.Seen == "2,1 3,1 4,1 5,1 6,1" && r.Logs.Any(l => l.Contains($"漏扫：格 {G(1, 2, 1)}、{G(1, 3, 1)}、{G(1, 4, 1)} 没收到")), $"连漏 3 格、下一帧在更前面：认，读到过的那一格不算漏扫（{r.Seen}）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            await r.DispatchAsync("A", Line);
            await Moving(r, G(1, 5, 1));
            await r.DriveAsync();
            check(r.Has("A Completed") && r.Seen == "2,1 3,1 4,1 5,1 6,1 7,1", $"车报本段完成：整段补上（{r.Seen}）");
        }
    }

    private static async Task LiftAsync(Action<bool, string> check)
    {
        // 车在轿厢里、没有换层记录：不发驶出；从轿厢里起步换层的照旧
        await using (var r = await Rig.StartAsync(G(1, 0, 0)))
        {
            await r.DispatchAsync("OUT", (1, 0, 0), (1, 1, 0), (1, 2, 0));
            for (int i = 0; i < 6; i++) await r.FrameAsync(G(1, 0, 0), tick: true);
            check(r.Sent.Count == 0 && r.Has("OUT Failed") && r.Faults.Any(f => f.Code == "LiftCellBlocked" && f.Message.Contains("没有换层记录") && f.Message.Contains("遥控")), "车在轿厢里、没有换层记录：不发驶出，说明原因");
        }
        await using (var r = await Rig.StartAsync(G(1, 0, 0)))
        {
            r.MarkFails = true;
            await r.DispatchAsync("RIDE", (1, 0, 0), (2, 0, 0), (2, 1, 0), (2, 2, 0), (2, 3, 0));
            await r.RunAsync(() => r.Has("RIDE Completed") && r.Calls.Contains("写6"));
            check(r.Text == "建组,写5送车,写6,删组" && !r.Faults.Any(f => f.Code == "LiftLogFailed"), $"从轿厢里起步换层照旧；组建好了、标行失败只记日志（{r.Text}）");
        }
        // 取车自动重试那一下正好取消，命令其实写出去了：收尾要写 6
        foreach (bool retry in new[] { false, true })
            await using (var r = await Rig.StartAsync(G(1, 4, 0)))
            {
                var pickup = new TaskCompletionSource<LiftStepResult>();
                r.Pickup = n => retry && n == 1 ? Task.FromResult(new LiftStepResult(false, "通信断了")) : pickup.Task;
                await r.DispatchAsync("A", Ride);
                await r.RunAsync(() => r.Text.EndsWith(retry ? "取车,取车" : "取车"));
                await r.Gateway.CancelRouteAsync(1, CancelMode.FinishCurrentSegment);
                await r.RunAsync(() => r.Has("A Cancelled"));
                pickup.SetResult(new LiftStepResult(true));
                await r.RunAsync(() => r.Calls.Contains("删组"));
                check(r.Text.EndsWith("取车,写6,删组"), $"{(retry ? "取车重试" : "首次取车")}写出去的同时路线取消：收尾写 6 解锁（{r.Text}）");
            }
        // 叫了提升机、车还没进去：人取消的不写 6，程序自己取消的照写
        foreach (bool byHand in new[] { true, false })
            await using (var r = await Rig.StartAsync(G(1, 4, 0)))
            {
                r.Entry = new();
                await r.DispatchAsync("A", Ride);
                await r.RunAsync(() => r.Calls.Contains("取车"));
                r.Released.Clear();
                if (byHand) r.Gateway.DropLiftWait(1, "J");
                await r.Gateway.CancelRouteAsync(1, CancelMode.FinishCurrentSegment);
                await r.RunAsync(() => r.Calls.Contains("删组") && r.Released.Contains(1));
                check(r.Has("A Cancelled") && r.Calls.Contains("写6") == !byHand, $"叫了提升机、车没进去，{(byHand ? "人取消的：不写 6" : "程序自己取消的：写 6")}，都放开提升机（{r.Text}）");
            }
        // 重启后送车行状态没写进库，提升机的任务号却是这次送车：当作已送车接着做
        await using (var r = await Rig.StartAsync(G(2, 0, 0), x =>
        {
            x.Open.Add(new LiftOpenGroup(1, 1, 1, 2, new LiftTaskGroup(900, 11, 12), [LiftStepState.Running, LiftStepState.Waiting, LiftStepState.Waiting, LiftStepState.Waiting], 1));
            x.PlcNo = 12;
        }))
        {
            string? why = await r.SelfRecoverAsync();
            check(why?.Contains("换层") == true && r.Sent.Count == 0, $"重启前的换层还没接上：不能下发自恢复（{why}）");
            for (int i = 0; i < 6; i++) await r.FrameAsync(G(2, 0, 0), tick: true);
            bool asked = r.Resumes.Count > 0;
            await r.DispatchAsync("OUT", (2, 0, 0), (2, 1, 0), (2, 2, 0), (2, 3, 0));
            await r.RunAsync(() => r.Calls.Contains("删组"));
            check(asked && r.Has("OUT Completed") && r.Text == "写6,删组", $"送车行没标上、提升机任务号是这次送车：当作已送车，确认出车后驶出（{r.Text}）");
        }
        // 许可一到就开始换层，不等下一帧
        foreach (bool push in new[] { true, false })
            await using (var r = await Rig.StartAsync(G(1, 4, 0)))
            {
                var answer = new TaskCompletionSource<SegmentPermitResult>();
                if (push) r.Granted = 0; else r.Answer = answer.Task;
                await r.DispatchAsync("A", Ride);
                bool early = r.Calls.Count > 0;
                if (push) r.Push("A", Ride.Length - 1); else answer.SetResult(new SegmentPermitResult.Grant(Ride.Length - 1));
                await r.FlushAsync();
                check(!early && r.Text.StartsWith("建组,取车"), $"{(push ? "内核推来许可" : "问许可有了结果")}：当场建组叫提升机，不等下一帧（{r.Text}）");
            }
        // 登记位置以后再报一次换层结束；正在写 6、写 6 一直失败、车在轿厢里时不报
        await using (var r = await Rig.StartAsync(G(1, 4, 0)))
        {
            for (int i = 0; i < 3; i++) await r.FrameAsync(G(1, 4, 0), tick: true);
            r.Released.Clear();
            await r.Gateway.RequestStatusReportAsync(1);
            for (int i = 0; i < 3; i++) await r.FrameAsync(G(1, 4, 0), tick: true);
            check(r.Released.SequenceEqual([1]), "内核登记位置后要补报：车停在梯外、没有换层要做，再报一次换层结束");
            r.Released.Clear();
            bool broken = true;
            r.ExitDone = _ => Task.FromResult(new LiftStepResult(!broken, "通信断了"));
            await r.DispatchAsync("A", Ride);
            await r.RunAsync(() => r.Has("A Completed") && r.Calls.Count(c => c == "写6") > 1);
            await r.Gateway.RequestStatusReportAsync(1);
            for (int i = 0; i < 40; i++) await r.FrameAsync(G(2, 3, 0), tick: true);
            bool held = r.Released.Count == 0;
            broken = false;
            await r.RunAsync(() => r.Released.Count > 0);
            check(held && r.Calls.Contains("删组"), "写 6 一直失败：登记位置也不报换层结束，写成了才报");
        }
        await using (var r = await Rig.StartAsync(G(1, 0, 0)))
        {
            await r.Gateway.RequestStatusReportAsync(1);
            for (int i = 0; i < 10; i++) await r.FrameAsync(G(1, 0, 0), tick: true);
            bool held = r.Released.Count == 0;
            for (int i = 0; i < 4; i++) await r.FrameAsync(G(1, 3, 0), tick: true);
            check(held && r.Released.Contains(1), "车在轿厢里登记位置：不报换层结束，用遥控开出来停稳才报");
        }
        // 等别的换层组结束时不算在用提升机：删残留组能正常放开，不写 6，不会当成“提升机正给这台车用”
        await using (var r = await Rig.StartAsync(G(1, 4, 0)))
        {
            r.Busy = "组 900，车 2";
            r.Gateway.AddVehicle(2);
            for (int i = 0; i < 4; i++) await r.FrameAsync(G(1, 6, 3), rms: 2, tick: true);
            await r.DispatchAsync("A", Ride);
            for (int i = 0; i < 6; i++) await r.FrameAsync(G(1, 4, 0), tick: true);
            var view = r.Gateway.View(1)!;
            check(view is { LiftBlocked: 1, LiftId: null } && r.Sent.Count == 0 && !r.Calls.Contains("取车") && r.Idles.All(e => e.RmsId != 1 || e.Clean), $"提升机还有没完成的换层组：不叫梯、车不往梯口走，视图给出提升机编号（{r.Text}）");
            var (done, message) = await r.Gateway.EndLiftAsync(2, 1);
            check(done && r.Released.Contains(1) && !r.Calls.Contains("写6"), $"有车在等的提升机，人删残留组：不写 6，报换层结束（{message}）");
            r.Busy = null;
            await Task.Delay(1200);
            await r.RunAsync(() => r.Has("A Completed") && r.Calls.Contains("删组"));
            check(r.Gateway.View(1)!.LiftBlocked is null && r.Logs.Count(l => l.Contains("组 900")) == 1, "残留组没了以后接着换层做完，等的时候日志只记一次");
        }
        // 进口要在口对着的格转弯：残留组没了才开过去，不停在那一格上等
        await using (var r = await Rig.StartAsync(G(1, 6, 1), x => x.NoStop = G(1, 3, 0)))
        {
            r.Busy = "组 900，车 2";
            await r.DispatchAsync("A", [(1, 6, 1), (1, 5, 1), (1, 4, 1), (1, 3, 1), (1, 3, 0), .. Ride[2..]]);
            int from = G(1, 6, 1);
            for (int i = 0; i < 8; i++) if (r.Sent.Count > 0 && r.Gateway.View(1)!.Cell != r.Sent[^1].ToCell) await r.DriveAsync(); else await r.FrameAsync(r.Gateway.View(1)!.Cell ?? from, r.Sent.Count == 0 ? 0 : r.Sent[^1].TaskNo, tick: true);
            check(r.Gateway.View(1) is { LiftBlocked: 1, Cell: int at } && at == G(1, 3, 1), $"等残留组的时候开到口外能停的格等，不停在口对着的格上（停在 {r.Gateway.View(1)!.Cell % 8},{r.Gateway.View(1)!.Cell % 32 / 8}）");
            r.Busy = null;
            await Task.Delay(1200);
            await r.RunAsync(() => r.Has("A Completed") && r.Calls.Contains("删组"));
        }
        await using (var r = await Rig.StartAsync(G(1, 4, 0)))
        {
            r.Busy = "组 900，车 2";
            await r.DispatchAsync("A", Ride);
            await r.Gateway.CancelRouteAsync(1, CancelMode.FinishCurrentSegment);
            r.Released.Clear();
            for (int i = 0; i < 4; i++) await r.FrameAsync(G(1, 4, 0), tick: true);
            check(r.Has("A Cancelled") && r.Gateway.View(1)!.LiftBlocked is null && r.Released.Contains(1) && !r.Calls.Contains("写6"), "等的时候路线取消：不等了，报换层结束，没叫过梯不写 6");
        }
        // 人工取消：车停在口外、没叫过梯，锁住以后残留组刚好没了，也不再叫梯、不往里开；取消到了只删刚建的组
        await using (var r = await Rig.StartAsync(G(1, 4, 0)))
        {
            var told = new List<string>();
            r.Gateway.LiftNotCalled += e => told.Add(e.RouteId);
            r.Busy = "组 900，车 2";
            await r.DispatchAsync("A", Ride);
            for (int i = 0; i < 4; i++) await r.FrameAsync(G(1, 4, 0), tick: true);
            r.Gateway.DropLiftWait(1, "别的作业");
            await r.FlushAsync();
            bool other = told.Count == 0;
            r.Gateway.DropLiftWait(1, "J");
            await r.FlushAsync();
            r.Busy = null;
            await Task.Delay(1200);
            for (int i = 0; i < 6; i++) await r.FrameAsync(G(1, 4, 0), tick: true);
            check(other && told is ["A"] && r.Sent.Count == 0 && !r.Calls.Contains("取车"), $"人工取消锁住以后残留组没了：不再叫梯，车不往里开（{r.Text}）");
            await r.Gateway.CancelRouteAsync(1, CancelMode.FinishCurrentSegment);
            r.Released.Clear();
            for (int i = 0; i < 6; i++) await r.FrameAsync(G(1, 4, 0), tick: true);
            check(r.Has("A Cancelled") && r.Released.Contains(1) && r.Calls.Contains("删组") && !r.Calls.Contains("写6"), $"取消到了：刚建的组删掉，报换层结束，不写 6（{string.Join("、", r.Calls)}）");
        }
        // 组已经建了、叫了梯：人工取消不管它，照常换层
        await using (var r = await Rig.StartAsync(G(1, 4, 0)))
        {
            var told = new List<string>();
            r.Gateway.LiftNotCalled += e => told.Add(e.RouteId);
            await r.DispatchAsync("A", Ride);
            for (int i = 0; i < 4; i++) await r.FrameAsync(G(1, 4, 0), tick: true);
            r.Gateway.DropLiftWait(1, "J");
            await r.RunAsync(() => r.Has("A Completed") && r.Calls.Contains("删组"));
            check(told.Count == 0, "已经建了组、叫了梯：不放开，照常换层做完");
        }
    }

    private static async Task SendAsync(Action<bool, string> check)
    {
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            r.SendFails = true;
            string? why = await r.SelfRecoverAsync();
            check(why?.Contains("没连上") == true, $"自恢复没发出去：告诉人没发成（{why ?? "回了已下发"}）");
            r.SendFails = false;
            r.Fails = _ => true;
            _ = r.Gateway.ServiceAsync(1, MoveKind.PickUp, G(1, 1, 1), 1);
            await r.FlushAsync();
            why = await r.SelfRecoverAsync();
            check(why?.Contains("没结束的指令") == true && r.Sent.Count == 0, $"取货指令还在等写库：不能下发自恢复（{why}）");
        }
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            r.Gateway.PostOffline(1);
            await r.FlushAsync();
            string? why = await r.SelfRecoverAsync();
            check(why?.Contains("不在线") == true && r.Sent.Count == 0, $"车不在线：不能下发自恢复（{why}）");
        }
        // 车一直不读、发不出去：最多等 3 秒，位置照收，过后同号重发
        await using (var r = await Rig.StartAsync(G(1, 1, 1)))
        {
            r.SendHangs = true;
            _ = r.DispatchAsync("A", Line);
            await Task.Delay(200);
            r.SendHangs = false;
            r.Gateway.PostStatus(1, r.Status(G(1, 2, 1), 0, VehicleTaskResult.Success, VehicleRunState.Ready, false));
            bool alive = false;
            for (int i = 0; i < 100 && !(alive = r.Gateway.View(1)!.Cell == G(1, 2, 1)); i++) await Task.Delay(50);
            for (int i = 0; alive && i < 12; i++) await r.FrameAsync(G(1, 1, 1), tick: true);
            check(alive && r.Sent.Count > 0 && r.Sent.All(c => c.TaskNo == r.Sent[0].TaskNo), $"发帧一直不返回：3 秒后放开，车的上报照收，指令同号重发（{(alive ? "照收" : "卡住了")}，重发 {r.Sent.Count} 次）");
        }
        // 关停时自动收尾还在写 6：跟着一起取消，不拖住关停
        {
            var r = await Rig.StartAsync(G(1, 4, 0));
            r.ExitDone = async ct => { await Task.Delay(Timeout.Infinite, ct); return new LiftStepResult(true); };
            await r.DispatchAsync("A", Ride);
            await r.RunAsync(() => r.Calls.Contains("写6"));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await r.DisposeAsync();
            check(sw.Elapsed.TotalSeconds < 3, $"关停时自动收尾还没写完 6：跟着取消，关停用了 {sw.Elapsed.TotalSeconds:F1} 秒");
        }
    }

    /// <summary>网关和一台车；车、提升机、台账、许可都由用例直接摆布。时钟是假的：每帧走 500 毫秒，不开定时器</summary>
    private sealed class Rig : IVehicleLink, IVehicleCodec, ISegmentPermitPort, IDeviceTaskStore, ILiftService, ILiftTaskLog, IClock, IAsyncDisposable
    {
        private readonly object _lock = new();
        private long _ticks = new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc).Ticks;
        private int _seq, _done, _pickups;
        private readonly List<string> _progress = [], _seen = [];
        public TcpVehicleGateway Gateway = null!;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Logs = new();
        public readonly List<VehicleFaulted> Faults = [];
        public readonly List<VehicleIdleConfirmed> Idles = [];
        public readonly List<VehicleLiftResume> Resumes = [];
        public readonly List<int> Released = [];
        public readonly List<bool> Invalidated = [];
        public bool Has(string s) { lock (_lock) return _progress.Contains(s); }
        /// <summary>按先后报给内核的格（x,y），不含起步前的</summary>
        public string Seen { get { lock (_lock) return string.Join(" ", _seen); } }

        public static async Task<Rig> StartAsync(int cell, Action<Rig>? setup = null, int no = 0, VehicleTaskResult result = VehicleTaskResult.Success)
        {
            var r = new Rig();
            setup?.Invoke(r);
            var map = new SiteMap(8, 4, Enumerable.Range(0, 64).Select(i => new CellMeta(i, i % 8, i % 32 / 8, CellType.Road)).ToArray(), Layers: [1, 2],
                Facilities: [new FacilityResource(ResourceKind.Lift, 1, "L1", [new(1, 0), new(2, 0)], 5, 5, Approach: [new(1, 1), new(1, 2), new(2, 1), new(2, 2)])]);
            var g = r.Gateway = new TcpVehicleGateway(map, new FourWayModelAdapter("m"), r, r, r, r, new VehicleGatewayOptions { TimerMs = 0, OfflineMs = 60000 }, new LiftBinding(r, r), r.Logs.Enqueue);
            g.AttachPermitPort(r);
            g.PositionChanged += e => { lock (r._lock) if (e.RouteId is not null) r._seen.Add($"{e.Pose.CellIdx % 8},{e.Pose.CellIdx % 32 / 8}"); };
            g.TaskProgress += e => { lock (r._lock) r._progress.Add($"{e.RouteId} {e.Status}"); };
            g.Faulted += r.Faults.Add;
            g.IdleConfirmed += r.Idles.Add;
            g.LiftResume += r.Resumes.Add;
            g.LiftReleased += e => { if (e.RmsId == 1) r.Released.Add(e.LiftId); };
            g.CommandsInvalidated += e => r.Invalidated.Add(e.Success);
            g.AddVehicle(1);
            await g.RecoverAsync();
            for (int i = 0; i < 3; i++) await r.FrameAsync(cell, no, result);
            return r;
        }

        public ValueTask DisposeAsync() => Gateway.DisposeAsync();

        public int? NoStop;   // 不能停的格（层间线口对着的格）

        // ---------- 推着走 ----------
        public VehicleStatus Status(int cell, int no, VehicleTaskResult result, VehicleRunState run, bool moving) =>
            new(++_seq, no, result, cell, cell, run, moving, LoadState.Empty, false, false, 80, [], 0, 1);

        public async Task FrameAsync(int cell, int no = 0, VehicleTaskResult result = VehicleTaskResult.Success, VehicleRunState run = VehicleRunState.Ready, bool moving = false, bool tick = false, int rms = 1)
        {
            Advance(500);
            Gateway.PostStatus(rms, Status(cell, no, result, run, moving));
            if (tick) _ = Gateway.TickAsync().ContinueWith(t => t.Exception);   // 有等着的外部结果时 TickAsync 不返回，只管推一拍
            await FlushAsync();
        }

        /// <summary>等邮箱里现有的都处理完，再让刚有结果的外部操作投回来处理完</summary>
        public async Task FlushAsync()
        {
            for (int i = 0; i < 4; i++)
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Gateway.Post(1, () => { done.SetResult(); return Task.CompletedTask; });
                await done.Task;
                await Task.Delay(1);
            }
        }

        public async Task DispatchAsync(string id, params (int L, int X, int Y)[] at)
        {
            var poses = at.Select((p, i) => new Pose(p.L, G(p.L, p.X, p.Y), i > 0 && at[i - 1].Y != p.Y ? TravelAxis.Cross : TravelAxis.Main)).ToList();
            var acts = at.Select((p, i) => i == 0 ? null : new MoveAction(at[i - 1].L != p.L ? MoveKind.ChangeLayer : i > 1 && poses[i - 1].Axis != poses[i].Axis ? MoveKind.Turn90 : MoveKind.MoveStraight)).ToList();
            await Gateway.DispatchRouteAsync(1, new Route(id, poses, acts, [], [], 0, 0, true, LegalStops: NoStop is not int no ? null : poses.Select((p, i) => i == poses.Count - 1 || p.CellIdx != no).ToList(), Job: new JobContext("J", default)));
            await FlushAsync();
        }

        /// <summary>车一下走到最近一条指令的终点，报完成</summary>
        public async Task DriveAsync()
        {
            var c = Sent[^1];
            _done = Sent.Count;
            for (int i = 0; i < 3; i++) await FrameAsync(c.ToCell, c.TaskNo, tick: true);
        }

        /// <summary>有指令就走，没有就停着报空闲，直到 done</summary>
        public async Task RunAsync(Func<bool> done)
        {
            for (int i = 0; i < 100 && !done(); i++)
                if (Sent.Count > _done) await DriveAsync();
                else await FrameAsync(Gateway.View(1)!.Cell!.Value, Sent.Count == 0 ? 0 : Sent[^1].TaskNo, tick: true);
            if (!done()) throw new InvalidOperationException($"没有等到结果：{Text}；{string.Join("、", _progress)}\n{string.Join("\n", Logs.TakeLast(15))}");
        }

        public async Task<string?> SelfRecoverAsync()
        {
            try { await Gateway.SendSelfRecoverAsync(1, 50); return null; }
            catch (InvalidOperationException ex) { return ex.Message; }
        }

        // ---------- 时钟 ----------
        public DateTime UtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
        public void Advance(int ms) => Interlocked.Add(ref _ticks, ms * TimeSpan.TicksPerMillisecond);

        // ---------- 车：只记收到的指令 ----------
        public readonly List<VehicleCommand> Sent = [];
        public volatile bool SendFails, SendHangs;
        public Task SendAsync(int rmsId, byte[] frame, CancellationToken ct = default)
        {
            if (SendFails) throw new InvalidOperationException("车没连上");
            if (SendHangs) return new TaskCompletionSource().Task;
            Sent.Add(JsonSerializer.Deserialize<VehicleCommand>(frame)!);
            return Task.CompletedTask;
        }
        public event Action<int, byte[]>? FrameReceived { add { } remove { } }
        public event Action<int>? Disconnected { add { } remove { } }
        public string Protocol => "test";
        public VehicleStatus? Decode(byte[] frame) => null;
        public Task<EncodedCommand> EncodeAsync(int rmsId, VehicleCommand c) => Task.FromResult(new EncodedCommand(JsonSerializer.SerializeToUtf8Bytes(c), []));
        public int NextTaskNo(int previous) => previous % 255 + 1;

        // ---------- 许可：放行到第 Granted 步 ----------
        public int Granted = int.MaxValue;
        public Task<SegmentPermitResult>? Answer;
        public event Action<PermitPush>? PermitAvailable;
        public void Push(string route, int to) { Granted = to; PermitAvailable?.Invoke(new PermitPush(1, route, to)); }
        public Task<SegmentPermitResult> RequestPermitAsync(int rmsId, string routeId, int fromStep, int toStep, CancellationToken ct = default) =>
            Answer ?? Task.FromResult<SegmentPermitResult>(Granted >= toStep ? new SegmentPermitResult.Grant(toStep)
                : Granted >= fromStep ? new SegmentPermitResult.Truncated(Granted, new PermitBlocker(null, Granted + 1, WaitReason.RouteExpired)) : new SegmentPermitResult.Hold(new PermitBlocker(null, fromStep, WaitReason.RouteExpired)));

        // ---------- 指令台账：同真库，一台车只能有一条在用的，同一条路线的序号不能重复 ----------
        public readonly Dictionary<long, DeviceTask> Rows = [];
        public Func<DeviceTask, bool>? Late, Fails;   // Late = 报了超时，其实写进去了；Fails = 没写进
        public int Clashes;
        public Func<DeviceTask, Task?>? Slow;   // 写得慢：给的任务完成时才写进去
        public IReadOnlyList<DeviceTask> Active { get { lock (Rows) return Rows.Values.Where(t => t.IsActive).ToList(); } }
        public Task SaveAsync(DeviceTask t)
        {
            return Slow?.Invoke(t) is { } wait ? LaterAsync() : Write(t);
            async Task LaterAsync() { await wait; await Write(t); }
        }
        private Task Write(DeviceTask t)
        {
            lock (Rows)
            {
                if (Fails?.Invoke(t) == true) return Task.FromException(new TimeoutException("测试：写库超时"));
                if (t.IsActive && Rows.Values.Any(x => x.RmsId == t.RmsId && x.IsActive && x.TaskId != t.TaskId)) { Clashes++; return Task.FromException(new InvalidOperationException("测试：一台车只能有一条在用的指令")); }
                if (Rows.Values.Any(x => x.RouteId == t.RouteId && x.Seq == t.Seq && x.TaskId != t.TaskId)) { Clashes++; return Task.FromException(new InvalidOperationException("测试：同一条路线的序号重复")); }
                Rows[t.TaskId] = t;
                return Late?.Invoke(t) == true ? Task.FromException(new TimeoutException("测试：写库超时")) : Task.CompletedTask;
            }
        }
        public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) => Task.FromResult(Active);
        public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() => Task.FromResult(Active);
        public Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId) => Task.FromResult(Active);
        public Task ClearAsync() => Task.CompletedTask;

        // ---------- 提升机和换层台账：默认每一步都马上成 ----------
        public readonly List<string> Calls = [];
        public string Text { get { lock (Calls) return string.Join(",", Calls); } }
        private void Call(string what) { lock (Calls) Calls.Add(what); }
        public readonly List<LiftOpenGroup> Open = [];
        public int PlcNo;
        public bool MarkFails;
        public volatile string? Busy;   // 提升机上别的没完成的换层组
        public Func<int, Task<LiftStepResult>>? Pickup;   // 参数：第几次
        public Func<CancellationToken, Task<LiftStepResult>>? ExitDone;
        private static Task<LiftStepResult> Ok => Task.FromResult(new LiftStepResult(true));
        public Task<LiftStepResult> SendPickupAsync(int liftId, int layer, int taskNo, CancellationToken ct = default) { Call("取车"); return Pickup?.Invoke(++_pickups) ?? Ok; }
        public TaskCompletionSource<LiftStepResult>? Entry, Exit;   // 进车、出车门控什么时候放行；不给就马上放行
        public Task<LiftStepResult> WaitEntryReadyAsync(int liftId, int layer, int taskNo, CancellationToken ct = default) => Entry?.Task ?? Ok;
        public Task<LiftStepResult> EntryDoneAndSendAsync(int liftId, int toLayer, int taskNo, CancellationToken ct = default) { Call("写5送车"); return Ok; }
        public Task<LiftStepResult> WaitExitReadyAsync(int liftId, int toLayer, int taskNo, CancellationToken ct = default) => Exit?.Task ?? Ok;
        public Task<LiftStepResult> ExitDoneAsync(int liftId, CancellationToken ct = default) { Call("写6"); return ExitDone?.Invoke(ct) ?? Ok; }
        public Task<LiftTaskNoResult> ReadTaskNoAsync(int liftId, CancellationToken ct = default) => Task.FromResult(new LiftTaskNoResult(true, PlcNo));
        public Task<(LiftTaskGroup? Group, string? Busy)> CreateAsync(int rmsId, int liftId, int fromLayer, int toLayer, CancellationToken ct = default)
        {
            if (Busy is { } b) return Task.FromResult<(LiftTaskGroup?, string?)>((null, b));
            Call("建组");
            return Task.FromResult<(LiftTaskGroup?, string?)>((new LiftTaskGroup(901, 21, 22), null));
        }
        public Task MarkAsync(LiftTaskGroup group, LiftStep step, LiftStepState state, string? note = null, CancellationToken ct = default) => MarkFails ? Task.FromException(new TimeoutException("测试：标行超时")) : Task.CompletedTask;
        public Task FinishAsync(LiftTaskGroup group, bool exited, CancellationToken ct = default) { Call("删组"); return Task.CompletedTask; }
        public Task<IReadOnlyList<LiftOpenGroup>> LoadOpenAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<LiftOpenGroup>>(Open);
    }
}
