using Kean.Domain;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;

/// <summary>历史记录在真库上的检查：换图清空、按保留天数清理</summary>
static class HistoryChecks
{
    const string Site = "SXC";

    static Task<T> WriteAsync<T>(IServiceProvider sp, Func<IServiceProvider, Task<T>> work) => sp.GetRequiredService<IBackgroundWorkUnit>().Execute(work);
    static async Task<List<T>> AllAsync<T>(IServiceProvider sp) where T : IEntity { await using var s = sp.CreateAsyncScope(); return (await s.ServiceProvider.GetRequiredService<IDefaultDb>().From<T>().Select()).ToList(); }

    static kernel_job Job(string id, string status, int segment, int? car, DateTime at) => new()
    {
        site_id = Site, job_id = id, kind = "Transport", status = status, active = car != null, segment = segment, claimed_by = car, claim_version = 1, job_version = 3, requirement_json = "{}",
        order_time_utc = at, created_at_utc = at, updated_at_utc = at, status_since_utc = at,
    };
    static device_task Task_(long id, string job, string kind, string state, DateTime at) => new()
    {
        task_id = id, site_id = Site, rms_id = 7, route_id = "R-" + id, kind = kind, state = state, active = state != "Completed", wire_command_id = "W" + id, command_payload_json = "{}", payload_hash = [1],
        job_id = job, created_at_utc = at, updated_at_utc = at, finished_at_utc = state == "Completed" ? at : null,
    };
    static move_request Move(string id, string job, string state, DateTime at) => new()
    {
        site_id = Site, request_id = id, job_id = job, claim_version = 1, segment = 1, rms_id = 7, purpose = "Job", remaining_intent_json = "{}", payload_json = "{}", payload_hash = [1], state = state,
        outcome = state == "Ended" ? "Completed" : null, order_time_utc = at, submitted_at_utc = at, updated_at_utc = at,
    };

    /// <summary>
    /// 按保留天数清理（R6-04、05）：每张表放一条截止前的、一条截止后的，加上没结束的；过期的删掉，别的都在。
    /// 再让设备指令历史删不动：别的表照样清，作业历史这次不删
    /// </summary>
    public static async Task CleanAsync(IServiceProvider sp, Action<bool, string> check, Func<string, int, Task<int>> add, Func<string, Task<IAsyncDisposable>> breakTable)
    {
        const int Days = 90;
        DateTime cut = DateTime.Today.AddDays(-Days), old = cut.AddSeconds(-1), now = cut.AddSeconds(1), oldUtc = old.ToUniversalTime(), nowUtc = now.ToUniversalTime();
        string Text(DateTime t) => t.ToString("yyyy-MM-dd HH:mm:ss");
        int open = await add("OLD", 7);   // 过了 90 天还没结束的控制单：留痕不能删
        async Task FillAsync(int k) => await WriteAsync(sp, async s =>
        {
            var db = s.GetRequiredService<IDefaultDb>();
            await s.GetRequiredService<Kean.Infrastructure.Database.Repository.Wms.IWmsDb>().From<Kean.Infrastructure.Database.Repository.Wms.Entities.IO_CONTROL>().Where(c => c.CONTROL_ID == open).Update(new { CONTROL_BEGIN_TIME = old });
            for (int i = 0; i < 2; i++)
            {
                var (at, utc) = i == 0 ? (old, oldUtc) : (now, nowUtc);
                int no = 900000 + k * 10 + i;
                await db.From<kernel_audit_his>().Add(new() { audit_id = Guid.NewGuid(), site_id = Site, operation_id = Guid.NewGuid(), actor = "t", kind = "t", before_json = "{}", after_json = "{}", at_utc = utc });
                await db.From<outbox_msg_his>().Add(new() { outbox_id = Guid.NewGuid(), site_id = Site, seq = no, aggregate_type = "Job", aggregate_id = "t", event_type = "t", payload_json = "{}", created_at_utc = utc, updated_at_utc = utc });
                var task = Task_(no, "T", "Straight", "Completed", utc);
                await db.From<device_task_his>().Add(new() { task_id = no, site_id = Site, rms_id = 7, route_id = "R", kind = task.kind, state = task.state, wire_command_id = "W", command_payload_json = "{}", payload_hash = [1], created_at_utc = utc, updated_at_utc = utc });
                var move = Move("T" + no, "T", "Ended", utc);
                await db.From<move_request_his>().Add(new() { site_id = Site, request_id = move.request_id, job_id = "T", purpose = "Job", remaining_intent_json = "{}", payload_json = "{}", payload_hash = [1], state = "Ended", order_time_utc = utc, submitted_at_utc = utc, updated_at_utc = utc });
                await db.From<kernel_job_his>().Add(new() { site_id = Site, job_id = "T" + no, kind = "Transport", status = "Completed", requirement_json = "{}", order_time_utc = utc, created_at_utc = utc, updated_at_utc = utc });
                await db.From<vehicle_alarm>().Add(new() { alarm_id = Guid.NewGuid(), site_id = Site, level = "Warning", kind = "t", message = "t", at_utc = oldUtc, cleared_at_utc = utc, updated_at_utc = utc });
                await db.From<vehicle_charge>().Add(new() { site_id = Site, job_id = "C" + no, rms_id = 7, charger_code = "C1", start_utc = oldUtc, end_utc = utc });
                await db.From<tick_epoch>().Add(new() { site_id = Site, writer_instance_id = "t", startup_utc = oldUtc, ended_at_utc = utc });
                await db.From<wcs_user_op>().Add(new() { site_id = Site, operation_id = Guid.NewGuid(), op_type = "t", target_type = "t", target_id = "t", operator_id = "t", reason = "", evidence_json = "{}", authorization_state = "Done", requested_at_utc = utc, updated_at_utc = utc });
                await db.From<evasion_stat>().Add(new() { site_id = Site, stat_date = i == 0 ? cut.AddDays(-1) : cut, segment_cell = no });
                await db.From<rms_tasks_his>().Add(new() { Task_id = no, Task_no = no, Relative_task_no = -1, Rms_Id = 7, end_time = at, create_time = at, update_time = at, status = 999 });
                await db.From<Kean.Infrastructure.Database.Repository.Wms.Entities.IO_CONTROL_HIS>().Add(new() { CONTROL_ID = no, CONTROL_STATUS = 999, CONTROL_TASK_TYPE = 1, CONTROL_BEGIN_TIME = Text(old), CONTROL_END_TIME = Text(at) });
                await db.From<Kean.Infrastructure.Database.Repository.Wms.Entities.IO_CONTROL_HIS>().Add(new() { CONTROL_ID = no + 1000, CONTROL_STATUS = 999, CONTROL_TASK_TYPE = 1, CONTROL_BEGIN_TIME = Text(at), CONTROL_END_TIME = i == 0 ? null : "" });
                await db.From<Kean.Infrastructure.Database.Repository.Wms.Entities.IO_CONTROL_APPLY_HIS>().Add(new() { CONTROL_APPLY_ID = no, STOCK_BARCODE = "HIS", APPLY_TASK_STATUS = 0, CONTROL_APPLY_TYPE = "1", WAREHOUSE_CODE = "1", DEVICE_CODE = "D", CREATE_TIME = Text(at) });
                await db.From<business_flow_trace>().Add(new() { control_id = no, task_kind = 1, created_at_utc = utc, updated_at_utc = utc });
                await db.From<business_flow_segment>().Add(new() { control_id = no, task_id = no, task_type = "t", status = "Completed", updated_at_utc = utc });
                await db.From<T_SYS_LOG>().Add(new() { LOG_TIME = at, LOG_MSG = "t", LOG_REQ = "t", CREATE_TIME = at, UPDATE_TIME = at });
                await db.From<T_SYS_SECURITY_LOG>().Add(new() { LOG_TIME = at, LOG_TAG = "t", LOG_CONTENT = "t", CREATE_TIME = at, UPDATE_TIME = at });
                await db.From<T_INF_HIS>().Add(new() { INF_TIME = at, INF_TYPE = "t", INF_SCOPE = "t", INF_FUNC = "t", LOG_TIME = at, CREATE_TIME = at, UPDATE_TIME = at });
                await db.From<T_DEVICE_ERROR>().Add(new() { ERROR_DEVICE = "D", ERROR_START = old, ERROR_END = at, CREATE_TIME = at, UPDATE_TIME = at });
            }
            return 0;
        });
        await FillAsync(0);
        await WriteAsync(sp, async s =>
        {
            var db = s.GetRequiredService<IDefaultDb>();
            // 没结束的，再老也留着；接口日志多放一些，一批删不完
            await db.From<vehicle_alarm>().Add(new() { alarm_id = Guid.NewGuid(), site_id = Site, level = "Warning", kind = "open", message = "t", at_utc = oldUtc.AddDays(-9), updated_at_utc = oldUtc });
            await db.From<vehicle_charge>().Add(new() { site_id = Site, job_id = "OPEN", rms_id = 7, charger_code = "C1", start_utc = oldUtc.AddDays(-9) });
            await db.From<tick_epoch>().Add(new() { site_id = Site, writer_instance_id = "open", startup_utc = oldUtc.AddDays(-9) });
            await db.From<business_flow_trace>().Add(new() { control_id = open, task_kind = 1, created_at_utc = oldUtc, updated_at_utc = oldUtc });
            await db.From<business_flow_segment>().Add(new() { control_id = open, task_id = open, task_type = "t", status = "Running", updated_at_utc = oldUtc });
            await db.From<Kean.Infrastructure.Database.Repository.Wms.Entities.IO_CONTROL_HIS>().Add(new() { CONTROL_ID = 905000, CONTROL_STATUS = 999, CONTROL_TASK_TYPE = 1 });
            await db.From<T_INF_HIS>().AddRange(Enumerable.Range(0, 2100).Select(_ => new T_INF_HIS { INF_TIME = old, INF_TYPE = "t", INF_SCOPE = "t", INF_FUNC = "t", LOG_TIME = old, CREATE_TIME = old, UPDATE_TIME = old }).ToList());
            return 0;
        });
        async Task CleanAsync()
        {
            await using var scope = sp.CreateAsyncScope();
            await new Kean.Application.Command.Implements.KernelService(scope.ServiceProvider.GetRequiredService<ICommandBus>(), scope.ServiceProvider.GetRequiredService<INotification>(), new() { SiteId = Site, HistoryKeepDays = Days },
                new Said(), null).DeleteHistory();
        }
        async Task<string> LeftAsync()   // 还剩哪些表有过期的；顺便数截止后的、没结束的
        {
            var bad = new List<string>();
            async Task Count<T>(Func<T, bool> mine, Func<T, bool> expired, int keep) where T : IEntity
            {
                var rows = (await AllAsync<T>(sp)).Where(mine).ToList();
                if (rows.Count(expired) is > 0 and var n) bad.Add($"{typeof(T).Name} 过期的还有 {n}");
                if (rows.Count(r => !expired(r)) != keep) bad.Add($"{typeof(T).Name} 该留 {keep} 实有 {rows.Count(r => !expired(r))}");
            }
            await Count<kernel_audit_his>(_ => true, r => r.at_utc < cut.ToUniversalTime(), 1);
            await Count<outbox_msg_his>(_ => true, r => r.updated_at_utc < cut.ToUniversalTime(), 1);
            await Count<device_task_his>(r => r.task_id >= 900000, r => r.created_at_utc < cut.ToUniversalTime(), 1);
            await Count<move_request_his>(r => r.job_id == "T", r => r.updated_at_utc < cut.ToUniversalTime(), 1);
            await Count<kernel_job_his>(r => r.job_id.StartsWith('T'), r => r.updated_at_utc < cut.ToUniversalTime(), 1);
            await Count<vehicle_alarm>(_ => true, r => r.cleared_at_utc < cut.ToUniversalTime(), 2);
            await Count<vehicle_charge>(r => r.job_id != "CHG-1", r => r.end_utc < cut.ToUniversalTime(), 2);
            await Count<tick_epoch>(_ => true, r => r.ended_at_utc < cut.ToUniversalTime(), 2);
            await Count<wcs_user_op>(_ => true, r => r.requested_at_utc < cut.ToUniversalTime(), 1);
            await Count<evasion_stat>(_ => true, r => r.stat_date < cut, 1);
            await Count<rms_tasks_his>(r => r.Task_no >= 900000, r => r.end_time < cut, 1);
            await Count<Kean.Infrastructure.Database.Repository.Wms.Entities.IO_CONTROL_HIS>(r => r.CONTROL_ID >= 900000, r => string.CompareOrdinal(string.IsNullOrEmpty(r.CONTROL_END_TIME) ? r.CONTROL_BEGIN_TIME ?? "9" : r.CONTROL_END_TIME, Text(cut)) < 0, 3);
            await Count<Kean.Infrastructure.Database.Repository.Wms.Entities.IO_CONTROL_APPLY_HIS>(r => r.STOCK_BARCODE == "HIS", r => string.CompareOrdinal(r.CREATE_TIME, Text(cut)) < 0, 1);
            await Count<business_flow_trace>(r => r.control_id >= 900000 || r.control_id == open, r => r.updated_at_utc < cut.ToUniversalTime() && r.control_id != open, 2);
            await Count<business_flow_segment>(r => r.control_id is >= 900000 and < 2000000000 || r.control_id == open, r => r.updated_at_utc < cut.ToUniversalTime() && r.control_id != open, 2);
            await Count<T_SYS_LOG>(_ => true, r => r.LOG_TIME < cut, 1);
            await Count<T_SYS_SECURITY_LOG>(_ => true, r => r.LOG_TIME < cut, 1);
            await Count<T_INF_HIS>(r => r.INF_FUNC == "t", r => r.INF_TIME < cut, 1);
            await Count<T_DEVICE_ERROR>(_ => true, r => r.ERROR_END < cut, 1);
            return string.Join("；", bad);
        }
        string before = await LeftAsync();
        await CleanAsync();
        string after = await LeftAsync();
        check(before.Split('；').Length >= 19 && after == "", $"清理：19 张表过期的都删了，截止后的、没结束的都在（{(after == "" ? "都对" : after)}）");

        await FillAsync(1);
        await using (await breakTable("device_task_his")) await CleanAsync();
        var jobs = (await AllAsync<kernel_job_his>(sp)).Count(j => j.job_id == "T900010");
        check(jobs == 1 && (await AllAsync<T_DEVICE_ERROR>(sp)).All(e => e.ERROR_END >= cut) && (await AllAsync<kernel_audit_his>(sp)).All(a => a.at_utc >= cut.ToUniversalTime()), "一张表删不动：别的表照样清；设备指令没删成时，作业历史这次不删");
        await CleanAsync();
        check((await AllAsync<kernel_job_his>(sp)).All(j => j.job_id != "T900010") && (await AllAsync<device_task_his>(sp)).All(t => t.task_id != 900010), "下一次接着清完");
    }

    /// <summary>换图清空（R6-03）：四张单分别是还没派车、去取货路上、已发取货指令、货在车上</summary>
    public static async Task MapAsync(IServiceProvider sp, Action<bool, string> check, Func<string, int, Task<int>> add, Func<Task> dispatch, Func<int, Task<rms_tasks>> car, Func<int, Task<int>> leg, Func<int, Task<string>> cancel)
    {
        var ids = new List<int>();
        foreach (string code in new[] { "M0", "M1", "M2", "M3" }) ids.Add(await add(code, 0));
        await dispatch();
        var rows = new List<rms_tasks>();
        foreach (int id in ids) rows.Add(await car(id));
        var at = DateTime.UtcNow.AddMinutes(-10);
        string Id(int i) => $"RMS-{rows[i].Task_no}-{rows[i].Task_id}";
        await WriteAsync(sp, async s =>
        {
            var db = s.GetRequiredService<IDefaultDb>();
            var (status, state, segment) = (new[] { 0, 1, 1, 3 }, new[] { "New", "Dispatched", "ManualRequired", "ManualRequired" }, new[] { 1, 1, 1, 2 });
            for (int i = 0; i < 4; i++)
            {
                long row = rows[i].Task_id; int st = status[i], rms = i == 0 ? 0 : 7;
                string job = Id(i);
                await db.From<rms_tasks>().Where(t => t.Task_id == row).Update(new { job_id = job, status = st, Rms_Id = rms, Rms_no = rms });
                await db.From<kernel_job>().Add(Job(job, state[i], segment[i], i == 0 ? null : 7, at));
            }
            await db.From<kernel_job>().Add(Job("RMS-1-1", "Completed", 2, 7, at));
            await db.From<device_task>().AddRange([Task_(1, Id(1), "Straight", "Sent", at), Task_(2, Id(2), "PickUp", "Unknown", at), Task_(3, "RMS-1-1", "DropOff", "Completed", at)]);
            await db.From<move_request>().AddRange([Move("Q1", Id(1), "Admitted", at), Move("Q2", "RMS-1-1", "Ended", at)]);
            await db.From<vehicle_charge>().Add(new() { site_id = Site, job_id = "CHG-1", rms_id = 8, charger_code = "C1", start_utc = at });
            return 0;
        });

        await WriteAsync(sp, async s => { await s.GetRequiredService<IKernelRuntimeRepository>().ClearForNewMapAsync(Site); return 0; });

        var jobs = (await AllAsync<kernel_job_his>(sp)).ToDictionary(j => j.job_id, j => j.status);
        check(jobs.Count == 5 && Enumerable.Range(0, 4).All(i => jobs[Id(i)] == "Cancelled") && jobs["RMS-1-1"] == "Completed" && (await AllAsync<kernel_job>(sp)).Count == 0,
            $"换图：没做完的作业在历史里是“已取消”，做完的照旧（{string.Join("，", jobs.Values)}）");
        var tasks = await AllAsync<device_task_his>(sp);
        check(tasks.Count == 3 && tasks.Count(t => t.state == "Cancelled" && !t.active && t.finished_at_utc != null) == 2 && (await AllAsync<device_task>(sp)).Count == 0, $"换图：设备指令进历史，没做完的记成已取消（{tasks.Count} 条）");
        var moves = await AllAsync<move_request_his>(sp);
        check(moves.Count == 2 && moves.All(m => m.state == "Ended") && moves.Any(m => m.outcome == "Cancelled") && (await AllAsync<move_request>(sp)).Count == 0, $"换图：行走请求进历史，没做完的记成已取消（{moves.Count} 条）");
        check((await AllAsync<vehicle_charge>(sp)) is [{ end_utc: not null, finished: false }], "换图：没结束的充电记上结束时间");
        var now = new List<rms_tasks>();
        foreach (int id in ids) now.Add(await car(id));
        check(now.All(r => r is { job_id: null, Rms_Id: 0, Rms_no: 0 }) && now.Select(r => r.status).SequenceEqual([0, 0, 1, 3]),
            $"换图：业务单和旧作业解开；没去取货的放回待派，发过取货指令、货在车上的不自动重派（状态 {string.Join("、", now.Select(r => r.status))}）");
        string no = await cancel(await leg(ids[3]));
        check(no == null && (await car(ids[3])).status == 900, $"换图后卡住的单：人在页面上能取消（{no ?? "成"}）");
    }

    /// <summary>清理出错只记日志，这里打出来好查</summary>
    sealed class Said : Microsoft.Extensions.Logging.ILogger<Kean.Application.Command.Implements.KernelService>
    {
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception ex, Func<TState, Exception, string> text)
        {
            if (ex != null) Console.WriteLine($"  日志：{text(state, ex)} {ex.GetBaseException().Message}");
        }
    }
}
