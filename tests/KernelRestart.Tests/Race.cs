using System.Diagnostics;
using Kean.Domain;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

/// <summary>指令记录：一边按作业号读，一边改同一条，不能互相锁死（R8-01）</summary>
static class Race
{
    public static async Task<int> RunAsync()
    {
        await using var db = await TempDb.CreateAsync("LOAD");
        return await MigrateCheck.StartAsync(db, "migrate-run") != 0 ? 1 : await MigrateCheck.StartAsync(db, "race-run");
    }

    public static async Task<int> ChildAsync()
    {
        const int Jobs = 4, Each = 5;
        await using var w = new World(Path.Combine(AppContext.BaseDirectory, "race.txt"), 20);
        var tasks = w.Services.GetRequiredService<IBackgroundWorkUnit<IDeviceTaskRepository>>();
        DeviceTaskModel Row(int i, string state) => new()
        {
            task_id = 1000 + i, site_id = "SXC", rms_id = 1001 + i, route_id = "R" + i, seq = i, kind = "PickUp", state = state, active = false, wire_command_id = "W" + i, command_payload_json = "{}", payload_hash = [1],
            job_id = "RMS-" + i % Jobs, created_at_utc = DateTime.UtcNow, updated_at_utc = DateTime.UtcNow,
        };
        for (int i = 0; i < Jobs * Each; i++) { int n = i; await tasks.Execute(r => r.InsertAsync(Row(n, "Sent"))); }
        // 实时表平时有几千行，太少的话数据库不走作业号索引
        foreach (var part in Enumerable.Range(0, 5000).Chunk(500))
            await tasks.Execute(async r => { foreach (int i in part) { var row = Row(i, "Completed"); (row.task_id, row.route_id, row.wire_command_id, row.job_id) = (100000 + i, "F" + i, "F" + i, "F-" + i / 9); await r.InsertAsync(row); } });
        await TempLedger.FromEnv().LocalAsync("UPDATE STATISTICS dbo.device_task");
        int reads = 0, writes = 0, dead = 0, other = 0;
        var clock = Stopwatch.StartNew();
        async Task Loop(Func<Task> body, Action count)
        {
            while (clock.Elapsed.TotalSeconds < 10)
                try { await body(); count(); }
                catch (Exception ex) { if (ex.GetBaseException() is SqlException { Number: 1205 }) Interlocked.Increment(ref dead); else { Interlocked.Increment(ref other); w.Write(ex.GetBaseException().Message); } }
        }
        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => Loop(() => tasks.Execute(async r => { await r.GetByJobAsync("SXC", "RMS-" + Random.Shared.Next(Jobs), 20); }), () => Interlocked.Increment(ref reads))))
            .Concat(Enumerable.Range(0, 6).Select(i => Task.Run(() => Loop(() => tasks.Execute(async r =>
            {
                int n = Random.Shared.Next(Jobs * Each);
                await r.GetForUpdateAsync(1000 + n);
                await r.UpdateAsync(Row(n, Random.Shared.Next(2) == 0 ? "Sent" : "Completed"));
            }), () => Interlocked.Increment(ref writes))))));
        bool ok = dead == 0 && other == 0;
        Console.WriteLine($"{(ok ? "通过" : "未通过")} 按作业号读指令、同时改指令：读 {reads} 次、改 {writes} 次，死锁 {dead} 次，别的错 {other} 次");
        return ok ? 0 : 1;
    }
}
