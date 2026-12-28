using FluentMigrator.Runner;
using Kean.Application.Query.Interfaces;
using Kean.Domain;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

/// <summary>第五轮第 3 轮在真库上的检查：写到一半断连接、列宽、两张单同时收尾、同时改负载、监控页读多少</summary>
static class ConnectionChecks
{
    static Task<T> WriteAsync<T>(IServiceProvider sp, Func<IServiceProvider, Task<T>> work) => sp.GetRequiredService<IBackgroundWorkUnit>().Execute(work);

    /// <summary>R7-01：同一条通道（长期复用的作用域）上，写到一半断连接、错误被接住、接着写；再做下一笔</summary>
    public static async Task CutAsync(IServiceProvider sp, Action<bool, string> check, Func<string, Task<object>> sql)
    {
        await using var scope = sp.CreateAsyncScope();
        var (unit, db) = (scope.ServiceProvider.GetRequiredService<IUnitOfWork>(), scope.ServiceProvider.GetRequiredService<IDefaultDb>());
        Task Add(int id) => db.From<T_DEVICE_ROUTE>().Add(new() { ROUTE_ID = id, ROUTE_START = "a" + id, ROUTE_END = "b", ROUTE_FLAG = true, CREATE_TIME = DateTime.Now, UPDATE_TIME = DateTime.Now });
        async Task<int> Left() { await using var s = sp.CreateAsyncScope(); return (await s.ServiceProvider.GetRequiredService<IDefaultDb>().From<T_DEVICE_ROUTE>().Where(r => r.ROUTE_ID >= 9000).Select()).Count(); }
        string caught = "没报错", after = "没报错";
        using (unit.Enter())
        {
            await Add(9001);
            await sql($"KILL {(short)(await db.Context.QueryAsync<short>("SELECT @@SPID")).Single()}");
            await Task.Delay(300);
            try { await Add(9002); } catch (Exception ex) { caught = ex.GetBaseException().GetType().Name; }
            try { await Add(9003); unit.Exit(); } catch (Exception ex) { after = ex.Message; }
        }
        check(caught != "没报错" && after.Contains("不能接着写") && await Left() == 0, $"写到一半连接断了：后面的不许写，什么都没留下（{after}，留下 {await Left()} 行）");
        string next = "成";
        try { using (unit.Enter()) { await Add(9004); unit.Exit(); } } catch (Exception ex) { next = ex.Message; }
        check(next == "成" && await Left() == 1, $"同一条通道的下一笔：重新开连接，照常提交（{next}）");
        try { using (unit.Enter()) { await Add(9005); throw new InvalidOperationException("测试：业务出错"); } } catch (InvalidOperationException) { }
        check(await Left() == 1, $"再下一笔业务出错：照常撤销（留下 {await Left()} 行，应为 1）");
    }

    /// <summary>R7-02：WMS 备注太长；R7-11：没发出去的原因太长</summary>
    public static async Task WidthAsync(IServiceProvider sp, Action<bool, string> check, string connection, Func<string, int, Task<int>> add, Func<Task<string>> generate, Func<int, Task<List<T_DEVICE_TASK>>> legs)
    {
        int id = await add("LONG", 0);
        await WriteAsync(sp, s => s.GetRequiredService<IWmsDb>().From<IO_CONTROL>().Where(c => c.CONTROL_ID == id).Update(new { CONTROL_REMARK = "a" + new string('备', 200) }));
        string no = await generate();
        var leg = (await legs(id)).SingleOrDefault();
        check(no == null && leg?.TASK_PARAMS == "a" + new string('备', 49), $"WMS 备注 201 个字：照常拆单，备注按列宽截断（{no}{leg?.TASK_PARAMS?.Length} 个字）");
        if (leg == null)
        {
            await WriteAsync(sp, s => s.GetRequiredService<IWmsDb>().From<IO_CONTROL>().Where(c => c.CONTROL_ID == id).Update(new { CONTROL_STATUS = 900 }));   // 别挡住后面的用例
            return;
        }

        if (typeof(IDefaultDb).Assembly.GetType("Kean.Infrastructure.Database.Repository.Default.Migrations.Version_028") is { } type)
        {
            await using var services = new ServiceCollection().AddFluentMigratorCore().ConfigureRunner(b => b.AddSqlServer().WithGlobalConnectionString(connection)).BuildServiceProvider();
            using var scope = services.CreateScope();
            for (int i = 0; i < 2; i++) scope.ServiceProvider.GetRequiredService<IMigrationRunner>().Up((FluentMigrator.IMigration)Activator.CreateInstance(type));   // 做两遍
        }
        string reason = new('因', 300), said = null;
        try { await WriteAsync(sp, s => s.GetRequiredService<IInstructionRepository>().UpdateState(leg.TASK_ID, InstructionState.Ready, [InstructionState.Ready], reason)); } catch (Exception ex) { said = ex.GetBaseException().Message; }
        check((await legs(id))[0].TASK_ERROR == reason, $"没发出去的原因 300 个字：写得进，页面看得到全部（{said}）");
    }

    /// <summary>R7-06：别的单的行正被锁着，这张单按任务号读、写、归档、删指令留痕都不用等</summary>
    public static async Task RowsAsync(IServiceProvider sp, Action<bool, string> check, string connection, rms_tasks mine, int myLeg, rms_tasks other)
    {
        await using var holder = new SqlConnection(connection);
        await holder.OpenAsync();
        await using var tx = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var c = new SqlCommand($"UPDATE dbo.rms_tasks SET br_back = 1 WHERE Task_id = {other.Task_id}", holder, tx)) await c.ExecuteNonQueryAsync();
        foreach (var (what, run) in new (string, Func<IServiceProvider, Task>)[]
        {
            ("人工取消、完成读业务单", s => s.GetRequiredService<IRMSTaskRepository>().GetRmsTaskByTaskNo(mine.Task_no)),
            ("人工取消、完成写状态", s => s.GetRequiredService<IRMSTaskRepository>().updateRmsStatusBayHand(mine.Task_no, 0)),
            ("改优先级", s => s.GetRequiredService<IRMSTaskRepository>().UpdateAsyncTaskLevel(new() { Task_no = mine.Task_no, task_level = 2 })),
            ("收尾归档", s => s.GetRequiredService<IRMSTaskHisRepository>().ArchiveRmsTask(mine.Task_no, DateTime.Now, 900)),
            ("删指令留痕", s => s.GetRequiredService<IInstructionRepository>().DeleteInstruction(myLeg)),
            ("收尾删行", s => s.GetRequiredService<IRMSTaskRepository>().DeleteRmsTask(new() { Task_no = mine.Task_no })),
        })
        {
            await using var scope = sp.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
            db.CommandTimeout = 2;
            string said = "不用等";
            using (scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Enter())   // 不提交，做完撤销
                try { await run(scope.ServiceProvider); } catch (Exception ex) { said = "等不到：" + ex.GetBaseException().Message.Split('\n')[0]; }
            check(said == "不用等", $"别的单的行锁着，{what}：{said}");
        }
        await tx.RollbackAsync();
    }

    /// <summary>R7-08：同时改同一条路径的负载、同一台设备的占用</summary>
    public static async Task LoadsAsync(IServiceProvider sp, Action<bool, string> check)
    {
        const int Times = 20;
        await WriteAsync(sp, async s => { await s.GetRequiredService<IDefaultDb>().From<T_DEVICE_ROUTE>().Add(new() { ROUTE_ID = 8000, ROUTE_START = "x", ROUTE_END = "y", ROUTE_FLAG = true, CREATE_TIME = DateTime.Now, UPDATE_TIME = DateTime.Now }); return 0; });
        await Task.WhenAll(Enumerable.Range(1, Times).Select(i => Task.Run(() => WriteAsync(sp, async s =>
        {
            await s.GetRequiredService<IDeviceRepository>().LoadRoute(8000, 1);
            await s.GetRequiredService<IDeviceRepository>().LockDevice("12006", i);
            return 0;
        }))));
        await using var scope = sp.CreateAsyncScope();
        int load = (await scope.ServiceProvider.GetRequiredService<IDefaultDb>().From<T_DEVICE_ROUTE>().Where(r => r.ROUTE_ID == 8000).Single()).ROUTE_LOAD;
        int locks = (await scope.ServiceProvider.GetRequiredService<IDeviceRepository>().GetDevice("12006")).Locked.Count();
        check(load == Times && locks == Times, $"{Times} 笔同时改路径负载、设备占用：一次都不丢（负载 {load}，占用 {locks} 个）");
        await WriteAsync(sp, async s => { await s.GetRequiredService<IDeviceRepository>().UnlockDevice("12006", [.. Enumerable.Range(1, Times)]); return 0; });
    }

    /// <summary>R9-10、R9-14：一台设备的参数写坏了，别的照常读出来；停用的路线只有 GetAllRoutes 读得到</summary>
    public static async Task DevicesAsync(IServiceProvider sp, Action<bool, string> check, Func<string, Task<object>> sql, string own)
    {
        await using var scope = sp.CreateAsyncScope();
        var devices = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
        int before = (await devices.GetDevices()).Count();
        await sql($"UPDATE {own}T_DEVICE_MAIN SET DEVICE_PARAMS = '{{坏的' WHERE DEVICE_ID = '1801'");
        await sql($"INSERT INTO {own}T_DEVICE_ROUTE (ROUTE_ID, ROUTE_START, ROUTE_END, ROUTE_WEIGHT, ROUTE_LOAD, ROUTE_STATUS, ROUTE_FLAG, CREATE_TIME, UPDATE_TIME) VALUES (8001, 'y', 'x', 1, 0, 1, 0, GETDATE(), GETDATE())");
        string all, enabled, idle;
        try
        {
            all = await ReadAsync(devices.GetDevices);
            enabled = await ReadAsync(() => devices.GetDevices(true));
            idle = await ReadAsync(() => devices.GetDevices(Kean.Domain.Device.Enums.DeviceState.Idle));
        }
        finally { await sql($"UPDATE {own}T_DEVICE_MAIN SET DEVICE_PARAMS = '{{}}' WHERE DEVICE_ID = '1801'"); }
        check(before == 2 && all == "12006" && enabled == "12006" && idle == "12006", $"一台设备的参数写坏了：跳过它，别的照常读出来（{all}；{enabled}；{idle}）");
        check((await devices.GetRoutes()).All(r => r.Id != 8001) && (await devices.GetAllRoutes()).Any(r => r is { Id: 8001, Enabled: false }), "停用的路线：算路读不到，对向检查读得到");
        await sql($"DELETE {own}T_DEVICE_ROUTE WHERE ROUTE_ID = 8001");

        static async Task<string> ReadAsync(Func<Task<IEnumerable<Kean.Domain.Device.Models.Device>>> read) { try { return string.Join("、", (await read()).Select(d => d.Id)); } catch (Exception ex) { return "抛错：" + ex.GetBaseException().Message; } }
    }

    /// <summary>R7-13：没做完的全读，做完的只取最近的几条；显示的内容和顺序不变</summary>
    public static async Task RecentAsync(IServiceProvider sp, Action<bool, string> check, Func<string, int, Task<int>> add)
    {
        int open = await add("RC", 11), noEnd = await add("RCN", 999);
        var done = new List<int>();
        for (int i = 0; i < 6; i++)
        {
            int id = await add("RC" + i, i % 2 == 0 ? 999 : 900);
            DateTime at = DateTime.Now.AddDays(1).AddMinutes(i);   // 比别的单都晚，排在做完的最前面
            await WriteAsync(sp, s => s.GetRequiredService<IWmsDb>().From<IO_CONTROL>().Where(c => c.CONTROL_ID == id).Update(new { CONTROL_END_TIME = at }));
            done.Add(id);
        }
        await using var scope = sp.CreateAsyncScope();
        var all = (await scope.ServiceProvider.GetRequiredService<IWmsDb>().From<IO_CONTROL>().Select()).ToList();
        int unfinished = all.Count(c => !(c.CONTROL_STATUS == 900 || c.CONTROL_STATUS == 999 && c.CONTROL_END_TIME != null));
        // 原来的顺序：没做完的在前，再按时间从近到远
        var expected = all.OrderBy(c => c.CONTROL_STATUS == 900 || c.CONTROL_STATUS == 999 && c.CONTROL_END_TIME != null).ThenByDescending(c => c.CONTROL_END_TIME ?? c.CONTROL_BEGIN_TIME).ThenByDescending(c => c.CONTROL_ID)
            .Take(unfinished + 3).Select(c => c.CONTROL_ID).ToList();
        var page = await scope.ServiceProvider.GetRequiredService<IBusinessFlowQuery>().GetRecentAsync("SXC", TimeZoneInfo.Local, unfinished + 3, default);
        var shown = page.Items.Select(i => Convert.ToInt32(i.GetType().GetProperties().First(p => p.Name is "Id" or "ControlId").GetValue(i))).ToList();
        check(shown.SequenceEqual(expected) && shown.Contains(open) && shown.Contains(noEnd) && shown.TakeLast(3).SequenceEqual([done[5], done[4], done[3]]), $"监控页：没做完的 {unfinished} 张都在，后面是最近做完的 3 张，顺序和原来一样（{shown.Count} 张）");
    }
}
