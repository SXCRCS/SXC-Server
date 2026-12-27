using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Kean.Application.Query.Interfaces;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// 大批量并发：13 台车、11 层，入库、出库、移库混着，每层一直压着十几张单。拆单、发送、取单、派车写库、收尾、自动完成各走各的循环，
/// 同时有人随机完成、取消（有时两个人同时点同一张）、改优先级，归档和历史清理不停地跑，监控页不停地查，车随机故障、断线。跑完停止下单，收干净后核对账目。
/// 历史表的数据照抄测试库，保留天数改成 1 天，让清理真的有东西可删。
/// </summary>
static class Load
{
    public static async Task<int> RunAsync(double minutes)
    {
        await using var db = await TempDb.CreateAsync("LOAD", withHistory: true);
        if (await MigrateCheck.StartAsync(db, "migrate-run") != 0) return 1;
        return await MigrateCheck.StartAsync(db, "load-run", minutes.ToString());
    }

    private sealed class Lane { public int Layer; public List<int> Cells = []; public int? Order; public bool Bad; }
    private sealed record Placed(int Id, int Type, Lane? From, Lane? To, string Start, string End);

    public static async Task<int> ChildAsync(double minutes)
    {
        const int PerLayer = 14;
        int failed = 0;
        void Check(bool ok, string what) { if (!ok) failed++; Console.WriteLine((ok ? "通过 " : "未通过 ") + what); }
        var ledger = TempLedger.FromEnv();
        string log = Path.Combine(AppContext.BaseDirectory, "load.txt");
        File.Delete(log);
        long before = Convert.ToInt64((await ledger.LocalAsync("SELECT (SELECT COUNT_BIG(*) FROM dbo.T_INF_HIS) + (SELECT COUNT_BIG(*) FROM dbo.kernel_audit_his) + (SELECT COUNT_BIG(*) FROM dbo.device_task_his)"))[0][0]);
        await ledger.LocalAsync("UPDATE dbo.T_DEVICE_ROUTE SET ROUTE_LOAD = 0;UPDATE dbo.T_DEVICE_MAIN SET DEVICE_LOCK = '';UPDATE dbo.WCS_CELL SET cell_status = 0, cell_status_rms = 0;DELETE FROM dbo.IO_CONTROL_HIS;DELETE FROM dbo.rms_tasks_his;DELETE FROM dbo.business_flow_trace;DELETE FROM dbo.business_flow_segment;DELETE FROM dbo.kernel_job_his");
        await ledger.WmsAsync("INSERT INTO dbo.IO_CONTROL (STOCK_BARCODE) VALUES ('-');DELETE FROM dbo.IO_CONTROL");

        await using var w = new World(log, 40, ("Charging:Enabled", "true"), ("HistoryKeepDays", "1"));
        var rnd = new Random(5);
        var cars = Enumerable.Range(0, 13).ToDictionary(i => 1001 + i, i => i < 11 ? $"{i + 1:D2}-08-03" : $"{i - 10:D2}-05-25");
        await w.PrepareAsync(cars, null);
        foreach (var c in w.Plant.Fleet.Cars.Values) c.Battery = 45 + rnd.Next(50);
        var lanes = w.Map.Layers!.SelectMany(l => Lanes(w, l)).ToList();
        foreach (var l in lanes) w.Plant.Fleet.Goods.UnionWith(l.Cells.Take(rnd.Next(l.Cells.Count + 1)));
        foreach (var part in w.Plant.Fleet.Goods.Chunk(500)) await ledger.LocalAsync($"UPDATE dbo.WCS_CELL SET cell_status = 1 WHERE cell_code IN ({string.Join(",", part.Select(c => $"'{w.Codes.CodeOf(c)}'"))})");
        await w.StartAsync();
        Console.WriteLine($"巷道 {lanes.Count} 条，开局有货 {w.Plant.Fleet.Goods.Count} 格");

        var open = new ConcurrentDictionary<int, Placed>();
        var done = new ConcurrentBag<(Placed Order, int Status)>();
        var hands = new ConcurrentDictionary<int, string>();     // 人点过的单 → 点成了什么
        var said = new ConcurrentDictionary<string, int>();
        bool supply = true, stop = false;
        int peak = 0;

        async Task SupplyAsync()
        {
            foreach (var r in await ledger.WmsAsync("SELECT CONTROL_ID, CONTROL_STATUS FROM dbo.IO_CONTROL WHERE CONTROL_STATUS >= 900"))
                if (open.TryRemove((int)r[0], out var p)) { done.Add((p, (int)r[1])); foreach (var l in new[] { p.From, p.To }) if (l != null) l.Order = null; }
            // 人点了完成、取消的，货在哪以现场为准；库里和现场不一样的巷道不再用
            var stored = (await ledger.LocalAsync("SELECT cell_code FROM dbo.WCS_CELL WHERE cell_status = 1")).Select(r => w.Codes.TryGetCell((string)r[0], out int c) ? c : -1).ToHashSet();
            HashSet<int> goods; lock (w.Plant.Gate) goods = [.. w.Plant.Fleet.Goods];
            int Full(Lane l) => l.Cells.TakeWhile(goods.Contains).Count();
            foreach (var l in lanes.Where(l => l.Order == null)) l.Bad = l.Cells.Any(c => goods.Contains(c) != stored.Contains(c)) || l.Cells.Count(goods.Contains) != Full(l);
            peak = Math.Max(peak, open.Count);
            if (!supply) return;
            foreach (int layer in w.Map.Layers!)
                while (open.Values.Count(p => (p.From ?? p.To)!.Layer == layer) < PerLayer)
                {
                    var free = lanes.Where(l => l is { Order: null, Bad: false }).ToList();
                    int kind = rnd.Next(10) switch { < 4 => 1, < 7 => 2, _ => 3 };
                    var from = kind == 1 ? null : Any(free.Where(l => l.Layer == layer && Full(l) > 0));
                    var to = kind == 2 ? null : Any(free.Where(l => l != from && Full(l) < l.Cells.Count && l.Layer == (kind == 3 && rnd.Next(5) == 0 ? 1 + rnd.Next(11) : layer)));
                    if (kind != 1 && from == null || kind != 2 && to == null) break;
                    string start = from == null ? new[] { "12015", "12011", "12004", "12008" }[rnd.Next(4)] : w.Codes.CodeOf(from.Cells[Full(from) - 1])!, end = to == null ? new[] { "12013", "12006" }[rnd.Next(2)] : w.Codes.CodeOf(to.Cells[Full(to)])!;
                    int id = await ledger.AddOneAsync(kind, start, end);
                    open[id] = new Placed(id, kind, from, to, start, end);
                    if (from != null) from.Order = id;
                    if (to != null) to.Order = id;
                }
            Lane? Any(IEnumerable<Lane> x) => x.ToList() is { Count: > 0 } list ? list[rnd.Next(list.Count)] : null;
        }
        async Task HandAsync()
        {
            if (open.Keys.ToList() is not { Count: > 0 } ids) return;
            int id = ids[Random.Shared.Next(ids.Count)];
            Task<string?> One(int what) => what switch
            {
                0 => w.OrderAsync(true, id), 1 => w.OrderAsync(false, id),
                2 => KernelCancelAsync(id),
                _ => w.OrderAsync(false, id),
            };
            int a = Random.Shared.Next(3);
            var results = Random.Shared.Next(3) == 0 ? await Task.WhenAll(Task.Run(() => One(a)), Task.Run(() => One((a + 1) % 3))) : [await One(a)];
            foreach (var r in results)
            {
                if (r == null) hands[id] = "成";
                said.AddOrUpdate(r == null ? "成" : Regex.Replace(r, @"[\d-]+", "#"), 1, (_, n) => n + 1);
            }
        }
        async Task<string?> KernelCancelAsync(int id) =>
            (await ledger.LocalAsync($"SELECT TOP 1 job_id FROM dbo.rms_tasks WHERE Relative_task_no = {id} AND job_id IS NOT NULL")).FirstOrDefault() is { } r ? await w.ManualAsync(new() { Action = KernelManualAction.CancelJob, JobId = (string)r[0] }) : "还没入池";
        async Task KernelAsync(Func<Kean.Application.Command.Interfaces.IKernelService, Task> work) { using var s = w.Services.CreateScope(); await work(s.ServiceProvider.GetRequiredService<Kean.Application.Command.Interfaces.IKernelService>()); }
        void Every(int ms, string name, Func<Task> body) => w.Loop(ms, name, () => stop ? Task.CompletedTask : body());

        await SupplyAsync();
        Every(200, "下单", SupplyAsync);
        Every(4000, "人工甲", () => supply ? HandAsync() : Task.CompletedTask);
        Every(5000, "人工乙", () => supply ? HandAsync() : Task.CompletedTask);
        Every(1000, "归档", () => KernelAsync(k => k.ArchiveFinished()));
        Every(3000, "清理", () => KernelAsync(k => k.DeleteHistory()));
        Every(500, "监控页", async () =>
        {
            using var s = w.Services.CreateScope();
            await s.ServiceProvider.GetRequiredService<IBusinessFlowQuery>().GetRecentAsync("SXC", TimeZoneInfo.Local, 100, default);
            var d = s.ServiceProvider.GetRequiredService<IDeviceService>();
            await d.GetControlList(null, null, null, null, null, null, true, null, null, null, null, null, null, "~controlID", 0, 50);
        });
        Every(6000, "现场故障", async () =>
        {
            if (!supply) return;
            var c = w.Plant.Fleet.Cars.Values.ElementAt(Random.Shared.Next(13));
            bool lost = Random.Shared.Next(2) == 0;
            if (w.Plant.Fleet.LiftAt(c.Cell) != null) return;
            if (lost) c.Lost = true; else c.Faulty = true;
            await Task.Delay(lost ? 9500 : 3000);
            c.Lost = c.Faulty = false;
        });

        // 停住等人的作业：按现场实际情况点重发；货放不下去的单人工取消
        Every(2000, "人工处理", async () =>
        {
            foreach (var r in await ledger.LocalAsync("SELECT job_id, claimed_by FROM dbo.kernel_job WHERE kind = 'Transport' AND status = 'ManualRequired'"))
                if (r[1] is int rms) { string? no = await w.ManualAsync(new() { Action = KernelManualAction.ResendJob, JobId = (string)r[0], Loaded = w.Plant.Fleet.Cars[rms].Loaded }); said.AddOrUpdate("重发：" + (no == null ? "成" : Regex.Replace(no, @"[\d-]+", "#")), 1, (_, n) => n + 1); }
        });

        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalMinutes < minutes)
        {
            await Task.Delay(30000);
            Console.WriteLine($"[{clock.Elapsed.TotalMinutes:F1} 分] 完成 {done.Count(d => d.Status == 999)}，取消 {done.Count(d => d.Status == 900)}，在做 {open.Count}，提交 {w.Commits.Seen.Values.Sum()} 次");
        }
        supply = false;
        var drain = Stopwatch.StartNew();
        int last = -1; var quiet = Stopwatch.StartNew();
        while (!open.IsEmpty && quiet.Elapsed.TotalSeconds < 60 && drain.Elapsed.TotalMinutes < 10) { await Task.Delay(500); if (open.Count != last) { last = open.Count; quiet.Restart(); } }
        var left = open.Values.ToList();
        foreach (var p in left.Take(12))
            Console.WriteLine($"  没做完 单 {p.Id}（{p.Type}）{p.Start}→{p.End}：控制单 {string.Join(" ", (await ledger.WmsAsync($"SELECT CONTROL_STATUS, ERROR_TEXT FROM dbo.IO_CONTROL WHERE CONTROL_ID = {p.Id}"))[0])}；指令 {string.Join("、", (await ledger.LocalAsync($"SELECT TASK_TYPE, TASK_STATUS FROM dbo.T_DEVICE_TASK WHERE TASK_GROUP = {p.Id} ORDER BY TASK_ORDER")).Select(r => $"{r[0]} {r[1]}"))}；业务单 {string.Join("、", (await ledger.LocalAsync($"SELECT Start_cell, End_Cell, status, Rms_Id, remark FROM dbo.rms_tasks WHERE Relative_task_no = {p.Id}")).Select(r => string.Join(" ", r)))}");
        await Task.Delay(3000);
        stop = true;
        await Task.Delay(1000);

        // ---------- 核对 ----------
        async Task Zero(string what, string sql, bool wms = false) { long n = Convert.ToInt64((await (wms ? ledger.WmsAsync(sql) : ledger.LocalAsync(sql)))[0][0]); Check(n == 0, $"{what}：{n}"); }
        Console.WriteLine($"下单 {done.Count + left.Count} 张（入库 {Kinds(1)}，出库 {Kinds(2)}，移库 {Kinds(3)}），完成 {done.Count(d => d.Status == 999)}，取消 {done.Count(d => d.Status == 900)}，没做完 {left.Count}；同时在做最多 {peak} 张；顶起 {w.Plant.Picks} 次、放下 {w.Plant.Drops} 次；乘梯 {w.Plant.Fleet.Cars.Values.Sum(c => c.LiftRides)} 次；提交 {w.Commits.Seen.Values.Sum()} 次");
        int Kinds(int t) => done.Count(d => d.Order.Type == t) + left.Count(p => p.Type == t);
        Console.WriteLine("人工点的结果：" + string.Join("；", said.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}")));
        Check(left.Count == 0, $"没做完的单 {left.Count} 张");
        var wmsRows = (await ledger.WmsAsync("SELECT CONTROL_ID, CONTROL_STATUS FROM dbo.IO_CONTROL")).ToDictionary(r => (int)r[0], r => (int)r[1]);
        var his = (await ledger.LocalAsync("SELECT CONTROL_ID, CONTROL_STATUS FROM dbo.IO_CONTROL_HIS")).GroupBy(r => (int)r[0]).ToDictionary(g => g.Key, g => g.Select(r => (int)r[1]).ToList());
        var ended = wmsRows.Where(x => x.Value >= 900).ToList();
        Check(ended.All(x => his.TryGetValue(x.Key, out var h) && h.SequenceEqual([x.Value])) && his.Count == ended.Count, $"控制单和它的历史一对一、状态一样（{ended.Count} 张）");
        await Zero("结束了的单还留着设备指令", $"SELECT COUNT(*) FROM dbo.T_DEVICE_TASK WHERE TASK_GROUP IN ({List(ended.Select(x => x.Key))})");
        await Zero("结束了的单还留着四向车单", $"SELECT COUNT(*) FROM dbo.rms_tasks WHERE Relative_task_no IN ({List(ended.Select(x => x.Key))})");
        await Zero("没有业务单的搬运作业还开着", "SELECT COUNT(*) FROM dbo.kernel_job j WHERE kind = 'Transport' AND status NOT IN ('Completed', 'Cancelled') AND NOT EXISTS (SELECT 1 FROM dbo.rms_tasks t WHERE t.job_id = j.job_id)");
        await Zero("同一张四向车单进了两次历史", "SELECT COUNT(*) FROM (SELECT Task_id FROM dbo.rms_tasks_his GROUP BY Task_id HAVING COUNT(*) > 1 UNION ALL SELECT MIN(Task_id) FROM dbo.rms_tasks_his WHERE Relative_task_no > 0 GROUP BY Relative_task_no, Start_cell, End_Cell HAVING COUNT(*) > 1) x");
        await Zero("作业在实时表和历史表里都有", "SELECT COUNT(*) FROM dbo.kernel_job j JOIN dbo.kernel_job_his h ON h.job_id = j.job_id");
        await Zero("设备任务在实时表和历史表里都有", "SELECT COUNT(*) FROM dbo.device_task j JOIN dbo.device_task_his h ON h.task_id = j.task_id");
        await Zero("一个作业取货成功两次", "SELECT COUNT(*) FROM (SELECT job_id FROM (SELECT job_id FROM dbo.device_task WHERE kind = 'PickUp' AND state = 'Completed' AND job_id LIKE 'RMS-%' UNION ALL SELECT job_id FROM dbo.device_task_his WHERE kind = 'PickUp' AND state = 'Completed' AND created_at_utc > DATEADD(hour, -1, GETUTCDATE()) AND job_id LIKE 'RMS-%') x GROUP BY job_id HAVING COUNT(*) > 1) y");
        await Zero("完成的作业没有放货完成的记录", "SELECT COUNT(*) FROM (SELECT job_id FROM dbo.kernel_job WHERE status = 'Completed' AND kind = 'Transport' UNION SELECT job_id FROM dbo.kernel_job_his WHERE status = 'Completed' AND kind = 'Transport') j WHERE NOT EXISTS (SELECT 1 FROM dbo.device_task d WHERE d.job_id = j.job_id AND d.kind = 'DropOff' AND d.state = 'Completed') AND NOT EXISTS (SELECT 1 FROM dbo.device_task_his d WHERE d.job_id = j.job_id AND d.kind = 'DropOff' AND d.state = 'Completed')");
        if (left.Count == 0) { await Zero("路径负载没清零", "SELECT ISNULL(SUM(ABS(ROUTE_LOAD)), 0) FROM dbo.T_DEVICE_ROUTE"); await Zero("设备占用没清", "SELECT COUNT(*) FROM dbo.T_DEVICE_MAIN WHERE DEVICE_LOCK <> ''"); }
        var store2 = (await ledger.LocalAsync("SELECT cell_code FROM dbo.WCS_CELL WHERE cell_status = 1")).Select(r => (string)r[0]).ToHashSet();
        var real = w.Plant.Fleet.Goods.Select(c => w.Codes.CodeOf(c)!).ToHashSet();
        var used = done.Where(d => hands.ContainsKey(d.Order.Id)).SelectMany(d => new[] { d.Order.Start, d.Order.End }).ToHashSet();
        var differ = store2.Except(real).Concat(real.Except(store2)).ToList();
        Check(differ.All(used.Contains), $"货位有没有货，库里和现场一致：不一样 {differ.Count} 格，其中不是人点过的单 {differ.Count(c => !used.Contains(c))} 格 {string.Join(" ", differ.Take(8))}");
        Check(w.Plant.Fleet.Violations.Count == 0, $"危险动作 {w.Plant.Fleet.Violations.Count} 条 {string.Join("；", w.Plant.Fleet.Violations.Take(5))}");
        long after = Convert.ToInt64((await ledger.LocalAsync("SELECT (SELECT COUNT_BIG(*) FROM dbo.T_INF_HIS) + (SELECT COUNT_BIG(*) FROM dbo.kernel_audit_his) + (SELECT COUNT_BIG(*) FROM dbo.device_task_his)"))[0][0]);
        Console.WriteLine($"清理、归档：三张大历史表 {before} → {after} 行");
        Console.WriteLine("出错、告警：" + string.Concat(File.ReadLines(log).Where(l => l.Contains("出错") || l.Contains("[Error]") || l.Contains("[Warning]") && !l.Contains("地图发布告警")).GroupBy(l => Regex.Replace(l[13..], @"[\d-]+", "#")).OrderByDescending(g => g.Count()).Take(25).Select(g => $"\n  {g.Count(),5} 次 {(g.First()[13..] is var t && t.Length > 230 ? t[..230] : t)}")));
        Console.WriteLine(failed == 0 ? "并发检查通过。" : $"并发检查 {failed} 条没过。");
        return failed;
    }

    private static string List(IEnumerable<int> ids) => string.Join(",", ids.Append(-99));

    /// <summary>货位沿 Y 进出：同一列连着的货位为一条巷道，从挨着轨道的一头进出，离进出口远的在前；避让点那两条不用</summary>
    private static List<Lane> Lanes(World w, int layer)
    {
        var map = w.Map;
        var keep = new HashSet<int> { w.Cell($"{layer:D2}-08-03"), w.Cell($"{layer:D2}-05-25") };
        CellType At(int x, int y) => y < 0 || y >= map.Height ? CellType.Wall : map.Cells[map.GlobalOf(layer, y * map.Width + x)].Type;
        var lanes = new List<Lane>();
        for (int x = 0; x < map.Width; x++)
            for (int y = 0; y < map.Height; y++)
            {
                if (At(x, y) != CellType.Cell) continue;
                int top = y;
                while (At(x, y + 1) == CellType.Cell) y++;
                var cells = Enumerable.Range(top, y - top + 1).Select(i => map.GlobalOf(layer, i * map.Width + x)).ToList();
                if (cells.Any(keep.Contains)) continue;
                if (At(x, top - 1) == CellType.Road) { cells.Reverse(); lanes.Add(new Lane { Layer = layer, Cells = cells }); }
                else if (At(x, y + 1) == CellType.Road) lanes.Add(new Lane { Layer = layer, Cells = cells });
            }
        return lanes;
    }
}
