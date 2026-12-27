using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// 断点：每个流程先正常跑一遍，记下全部写库的提交；再对每一处提交，用四种断法各跑一遍（杀进程的真的杀掉再起一个），最后的账目必须和正常跑的一样。
/// </summary>
static class Crash
{
    [DllImport("winmm.dll")] private static extern int timeBeginPeriod(int ms);
    private static readonly string[] Logs = ["|I:T_INF_HIS", "|I:kernel_audit", "|I:T_SYS_LOG,I:vehicle_alarm"];

    private sealed record Order(int Type, string From, string To);
    /// <summary>Hand：人的操作，隔一会儿调一次，返回真 = 都做完了</summary>
    private sealed record Flow(string Name, Order[] Orders, Func<World, TempLedger, Task<bool>>? Hand = null, bool FailPickup = false, bool TwoOnLayer2 = false);

    private static readonly Dictionary<int, string> Cars = new() { [1001] = "01-08-03", [1002] = "02-08-03", [1003] = "03-08-03" };
    private static readonly Flow[] Flows =
    [
        new("同层移库", [new(3, "01-01-08", "01-03-08")]),
        new("跨层移库", [new(3, "01-01-08", "02-03-08")]),
        new("入库", [new(1, "12015", "01-01-07")]),
        new("出库", [new(2, "01-01-08", "12013")]),
        new("内核换层", [new(3, "05-01-08", "05-03-08")], TwoOnLayer2: true),
        new("接WMS单", [new(2, "01-01-08", "12013")], async (w, l) => await OnceAsync(w, "WMS下单", async () => await SendAsync(w))),
        new("改终点", [new(3, "01-01-08", "01-03-08")], async (w, l) => await PausedAsync(w, l, async job => await w.ManualAsync(new() { Action = KernelManualAction.ChangeEnd, JobId = job, Cell = "01-03-07" }) is { } no && !no.Contains("相同") ? no : null, "终点")),
        new("取消整单没派车", [new(3, "01-01-08", "01-03-08")], async (w, l) => await PausedAsync(w, l, async _ => await l.EndedAsync(1) ? null : await w.OrderAsync(false, 1), "取消")),
        new("内核取消", [new(3, "01-01-08", "01-03-08")], async (w, l) => await OnceAsync(w, "取消", async () =>
            await l.JobAsync() is { Status: "Dispatched" } j && await l.StartedAsync() ? await w.ManualAsync(new() { Action = KernelManualAction.CancelJob, JobId = j.Id }) : await l.EndedAsync(1) ? null : "还没派车")),
        new("解绑重派", [new(3, "01-01-08", "01-03-08")], async (w, l) => await OnceAsync(w, "解绑", () => StoppedAsync(w, l, true)), true),
        new("解绑后完成整单", [new(3, "01-01-08", "01-03-08")], async (w, l) => await OnceAsync(w, "解绑", () => StoppedAsync(w, l, false)) && await OnceAsync(w, "完成", async () => await l.EndedAsync(1) ? null : await w.OrderAsync(true, 1)), true),
        new("解绑后取消整单", [new(3, "01-01-08", "01-03-08")], async (w, l) => await OnceAsync(w, "解绑", () => StoppedAsync(w, l, false)) && await OnceAsync(w, "取消", async () => await l.EndedAsync(1) ? null : await w.OrderAsync(false, 1)), true),
        new("取货失败重发", [new(3, "01-01-08", "01-03-08")], async (w, l) => await OnceAsync(w, "重发", async () =>
            await l.JobAsync() is { Status: "ManualRequired" } j ? await w.ManualAsync(new() { Action = KernelManualAction.ResendJob, JobId = j.Id, Loaded = false }) : await l.EndedAsync(1) || w.Plant.Picks > 0 ? null : "还没停下"), true),
    ];

    /// <summary>WMS 调真实的下任务接口；没收到“成功”就按同一个任务号再推一次</summary>
    private static async Task<string?> SendAsync(World w)
    {
        using var scope = w.Services.CreateScope();
        var api = ActivatorUtilities.CreateInstance<Kean.Presentation.Rest.Controllers.Public.CreateTaskController>(scope.ServiceProvider);
        string area = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["whArea"] ?? "";
        var r = Newtonsoft.Json.Linq.JObject.Parse(await api.CreateTask(Newtonsoft.Json.Linq.JToken.Parse($$"""{"priority":1,"tasks":[{"taskId":"W1","taskType":2,"whArea":"{{area}}","startNode":"080101","endNode":"12013","containerCode":"TP","batchNo":"B","materialCode":"M","materialName":"N"}]}""")));
        return (int)r["code"]! == 0 ? null : (string?)r["msg"];
    }

    /// <summary>做成了记在现场，进程重启也不重复点；没做成的过一会儿再点</summary>
    private static async Task<bool> OnceAsync(World w, string what, Func<Task<string?>> run)
    {
        if (w.Plant.Notes.Contains(what)) return true;
        Commits.Step.Value = "人工" + what;
        string? no = await run();
        if (no != null) { w.Write($"人工{what} 没成：{no}"); return false; }
        w.Write($"人工{what} 成");
        lock (w.Plant.Gate) w.Plant.Notes.Add(what);
        return true;
    }
    /// <summary>先暂停派车，单子入池后做一件事，再恢复派车</summary>
    private static async Task<bool> PausedAsync(World w, TempLedger l, Func<string, Task<string?>> run, string what) =>
        await OnceAsync(w, "暂停派车", () => w.ManualAsync(new() { Action = KernelManualAction.PauseDispatch }))
        && await OnceAsync(w, "下单", async () => { await l.AddAsync(Flows.First(f => f.Name == Current).Orders.Select(o => (o.Type, o.From, o.To))); return null; })
        && await OnceAsync(w, what, async () => await l.JobAsync() is { } j ? await run(j.Id) : await l.EndedAsync(1) ? null : "还没入池")
        && await OnceAsync(w, "恢复派车", () => w.ManualAsync(new() { Action = KernelManualAction.ResumeDispatch }));
    private static async Task<string?> StoppedAsync(World w, TempLedger l, bool again) =>
        await l.JobAsync() is not { } j ? "没有作业" : j.Status == "ManualRequired" ? await w.ManualAsync(new() { Action = KernelManualAction.UnbindJob, JobId = j.Id, Redispatch = again })
        : again && w.Plant.Notes.Contains("取货失败") && (j.Car == null || w.Plant.Picks > 0) ? null : "还没停下";
    private static string Current = "";

    // ---------- 一次运行 ----------

    /// <summary>crash-run 流程 断在哪 第几次 怎么断 日志名 [现场文件]</summary>
    public static async Task<int> ChildAsync(string[] a)
    {
        timeBeginPeriod(1);
        var flow = Flows.First(f => f.Name == a[1]);
        Current = flow.Name;
        string log = a[5], plant = log + ".json";
        bool resumed = a.Length > 6;
        var ledger = TempLedger.FromEnv();
        await using var w = new World(log, 20, ("Layer:NoCarWaitSeconds", "2"), ("Layer:DebounceSeconds", "1"), ("Layer:EvalPeriodSeconds", "1"), ("Layer:MinStaySeconds", "1"));
        (w.Commits.Target, w.Commits.Nth, w.Commits.How) = resumed ? (null, 0, Break.None) : (a[2], int.Parse(a[3]), Enum.Parse<Break>(a[4]));
        w.Commits.KillSession = async id => { w.Write($"---- 断开连接 {a[2]} 第 {a[3]} 次"); await ledger.KillAsync(id); };
        w.Commits.Kill = () => { w.Write($"---- 杀进程 {a[4]} {a[2]} 第 {a[3]} 次"); w.Commits.Dead = true; w.Plant.Save(plant); Process.GetCurrentProcess().Kill(); Thread.Sleep(Timeout.Infinite); };
        if (!resumed) await ledger.ResetAsync([.. flow.Orders.Where(o => !o.From.StartsWith("12")).Select(o => o.From)]);
        for (int turn = 0; ; turn++) try
        {
        await w.PrepareAsync(flow.TwoOnLayer2 ? new Dictionary<int, string> { [1001] = "01-08-03", [1002] = "02-08-03", [1003] = "02-05-25" } : Cars, resumed ? plant : null);
        break;
        }
        catch (Exception ex) when (turn == 0) { w.Write("地图没发布成，再来一次：" + ex.GetBaseException().Message); }
        if (flow.FailPickup) w.Plant.FailPickup = _ => w.Plant.Notes.Add("取货失败");
        bool paused = flow.Name is "改终点" or "取消整单没派车" or "接WMS单";   // 单子由人工步骤里下
        if (!resumed && !paused) await ledger.AddAsync(flow.Orders.Select(o => (o.Type, o.From, o.To)));
        await w.StartAsync();

        var clock = Stopwatch.StartNew();
        long stuck = 0;
        int byHand = 0;
        bool ended = false;
        while (clock.Elapsed.TotalSeconds < 60 && !ended)
        {
            await Task.Delay(100);
            bool hand = flow.Hand == null || await flow.Hand(w, ledger);
            ended = hand && await ledger.QuietAsync(flow.Orders.Length);
            // 该自动做完的停在“待人工”：等 3 秒，照实报告货在不在车上，人点重发
            if (hand && await ledger.JobAsync() is { Status: "ManualRequired" } j)
            {
                if (stuck == 0) stuck = clock.ElapsedMilliseconds;
                if (clock.ElapsedMilliseconds - stuck < 3000) continue;
                bool on = j.Car is int id && w.Plant.Fleet.Cars[id].Loaded;
                w.Write($"待人工：{j}，货{(on ? "" : "不")}在车上");
                if (await w.ManualAsync(new() { Action = KernelManualAction.ResendJob, JobId = j.Id, Loaded = on }) is { } no) w.Write("重发没成：" + no); else byHand++;
                stuck = 0;
            }
            else stuck = 0;
        }
        await Task.Delay(300);
        string bad = w.Plant.Fleet.Violations.Count == 0 ? "" : "；危险动作 " + string.Join("、", w.Plant.Fleet.Violations.Take(3));
        string books = await ledger.BooksAsync() + $"；顶起 {w.Plant.Picks} 次、放下 {w.Plant.Drops} 次；货 " + string.Join(" ", w.Plant.Fleet.Goods.Select(w.Codes.CodeOf).Order()) + bad;
        await File.WriteAllTextAsync(log + ".out", JsonSerializer.Serialize(new Result(ended, books, byHand, clock.Elapsed.TotalSeconds, w.Commits.Hit, w.Commits.Seen)));
        return 0;
    }
    private sealed record Result(bool Ended, string Books, int ByHand, double Seconds, bool Hit, Dictionary<string, int> Seen);

    private static async Task<Result?> OneAsync(TempDb db, string log, string flow, string target, int nth, Break how)
    {
        foreach (var f in new[] { log, log + ".out", log + ".json" }) File.Delete(f);
        string[] args = ["crash-run", flow, target, nth.ToString(), how.ToString(), log];
        int code = await MigrateCheck.StartAsync(db, args);
        if (File.Exists(log + ".json")) code = await MigrateCheck.StartAsync(db, [.. args, "resume"]);   // 被杀的：再起一个，接着现场做
        return File.Exists(log + ".out") ? JsonSerializer.Deserialize<Result>(await File.ReadAllTextAsync(log + ".out"))! : null;
    }

    /// <summary>只跑一处，看日志用</summary>
    public static async Task<int> SingleAsync(string flow, string target, int nth, Break how)
    {
        await using var db = await TempDb.CreateAsync("C99");
        if (await MigrateCheck.StartAsync(db, "migrate-run") != 0) return 1;
        string log = Path.Combine(AppContext.BaseDirectory, "one.txt");
        var r = await OneAsync(db, log, flow, target, nth, how);
        Console.WriteLine($"{(r?.Ended == true ? "做完" : "没做完")}，人工 {r?.ByHand} 次，{r?.Books}\n日志 {log}");
        return 0;
    }

    public static async Task<int> RunAsync(int parallel, string? only, int most)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "crash");
        Directory.CreateDirectory(dir);
        var dbs = new List<TempDb>();
        int failed = 0, runs = 0, missed = 0;
        var lines = new System.Collections.Concurrent.ConcurrentBag<string>();
        try
        {
            for (int i = 0; i < parallel; i++) dbs.Add(await TempDb.CreateAsync($"C{i}"));
            await Task.WhenAll(dbs.Select(async d => { if (await MigrateCheck.StartAsync(d, "migrate-run") != 0) throw new InvalidOperationException("迁移没成"); }));
            var free = new System.Collections.Concurrent.BlockingCollection<TempDb>();
            foreach (var d in dbs) free.Add(d);
            async Task<T> UseAsync<T>(Func<TempDb, Task<T>> run) { var d = await Task.Run(() => free.Take()); try { return await run(d); } finally { free.Add(d); } }

            var flows = Flows.Where(f => only == null || f.Name == only).ToList();
            await Task.WhenAll(flows.Select(async f =>
            {
                string Log(string s) => Path.Combine(dir, $"{f.Name}-{s}.txt");
                var normal = await UseAsync(d => OneAsync(d, Log("正常"), f.Name, "-", 0, Break.None));
                if (normal is not { Ended: true, ByHand: 0 }) { Interlocked.Increment(ref failed); Console.WriteLine($"未通过 {f.Name}：正常跑就没做完 {normal?.Books}（{Log("正常")}）"); return; }
                Console.WriteLine($"== {f.Name}：{normal.Seconds:F0} 秒，{normal.Seen.Count} 处、{normal.Seen.Values.Sum()} 次提交；{normal.Books}");
                // 内核自己的写库各流程都一样，只在走得最全的三个流程里断；日志、审计一类只在第一个流程里断
                bool kernel = f.Name is "跨层移库" or "内核换层" or "解绑重派", first = f.Name == "同层移库";
                bool Wanted(string label) => !label.StartsWith("内核|") || first || kernel && !Logs.Any(label.EndsWith);
                var jobs = normal.Seen.OrderBy(x => x.Key, StringComparer.Ordinal).Select((s, i) => (s.Key, s.Value, No: i)).Where(s => Wanted(s.Key))
                    .SelectMany(s => Enumerable.Range(1, Math.Min(s.Value, most)).Append((s.Value + 1) / 2).Append(s.Value).Distinct()
                    .SelectMany(n => Enum.GetValues<Break>().Where(b => b != Break.None).Select(how => (s.Key, s.No, n, how)))).ToList();
                await Task.WhenAll(jobs.Select(async j =>
                {
                    string log = Log($"{j.No:D2}-{j.n}-{j.how}");
                    var r = await UseAsync(d => OneAsync(d, log, f.Name, j.Key, j.n, j.how));
                    Interlocked.Increment(ref runs);
                    bool hit = r != null && (r.Hit || File.Exists(log + ".json"));
                    string verdict = r == null ? "没有结果（进程出错）" : !hit ? "没碰到" : !r.Ended ? "没做完：" + r.Books : r.Books != normal.Books ? "账目不一样：" + r.Books : r.ByHand > 0 ? $"要人工 {r.ByHand} 次" : "一样";
                    if (verdict == "没碰到") Interlocked.Increment(ref missed);
                    else if (verdict != "一样") { Interlocked.Increment(ref failed); Console.WriteLine($"未通过 {f.Name} {j.Key} 第 {j.n} 次 {j.how}：{verdict}（{Path.GetFileName(log)}）"); }
                    lines.Add($"{f.Name}\t{j.Key}\t{j.n}\t{j.how}\t{verdict}");
                }));
            }));
        }
        finally { foreach (var d in dbs) await d.DisposeAsync(); }
        await File.WriteAllLinesAsync(Path.Combine(dir, "结果.tsv"), lines.Order());
        Console.WriteLine($"断点：断了 {runs - missed} 次，没碰到 {missed} 次，不对的 {failed} 次；明细 {Path.Combine(dir, "结果.tsv")}");
        return failed;
    }
}
