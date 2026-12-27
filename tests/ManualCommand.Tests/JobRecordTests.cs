using System.Reflection;
using Kean.Domain;
using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Shared;
using MediatR;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

/// <summary>作业记录：同号复用、内存清理；内核停着时，已派车的单不能在设备指令页完成 / 取消。仓库都是假的，不连数据库。</summary>
static class JobRecordTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        static JobRecord New(string id) => new() { JobId = id, Kind = IntentKind.Transport, Pickup = new PoseGoal(1, 1), Dropoff = new PoseGoal(1, 2), OrderTimeUtc = DateTime.UtcNow };

        // 重启后内存里没有旧作业，库里有
        KernelJobModel? written = null;
        var repo = Fake.Of<IKernelJobRepository>((name, args) =>
        {
            if (name == nameof(IKernelJobRepository.GetJobForUpdateAsync)) return new KernelJobModel { job_id = "RMS-1001", status = "Completed", claim_version = 3 };
            if (name == nameof(IKernelJobRepository.OverwriteFinishedJobAsync)) written = (KernelJobModel)args[0]!;
            return name == nameof(IKernelJobRepository.TryUpdateJobVersionAsync) ? true : null;
        });
        var store = new PersistentJobStore(new WorkUnit<IKernelJobRepository>(repo), new KernelOptions());
        store.BindClock(t => DateTime.UnixEpoch.AddSeconds(t), u => (int)(u - DateTime.UnixEpoch).TotalSeconds);
        await store.AddAsync(New("RMS-1001"));
        var claim = await store.TryClaimAsync("RMS-1001", 1, 1, 0);
        check(written?.claim_version == 3 && claim is { Success: true, ClaimVersion: 4 }, "重启后任务号复用：认领版本接着库里旧作业的往上加");

        // 旧作业已经转进历史表，kernel_job 里没有这个号
        KernelJobModel? inserted = null;
        var archived = Fake.Of<IKernelJobRepository>((name, args) =>
        {
            if (name == nameof(IKernelJobRepository.GetArchivedClaimVersionAsync)) return 6L;
            if (name == nameof(IKernelJobRepository.InsertJobAsync)) inserted = (KernelJobModel)args[0]!;
            return name == nameof(IKernelJobRepository.TryUpdateJobVersionAsync) ? true : null;
        });
        var store2 = new PersistentJobStore(new WorkUnit<IKernelJobRepository>(archived), new KernelOptions());
        store2.BindClock(t => DateTime.UnixEpoch.AddSeconds(t), u => (int)(u - DateTime.UnixEpoch).TotalSeconds);
        await store2.AddAsync(New("RMS-1001"));
        claim = await store2.TryClaimAsync("RMS-1001", 1, 1, 0);
        check(inserted?.claim_version == 6 && claim is { Success: true, ClaimVersion: 7 }, "旧作业已转历史再复用任务号：认领版本接着历史里的往上加");

        // 只改优先级，状态没变：不记“变成某状态”，时间线不重复
        int events = 0;
        var quiet = new PersistentJobStore(new WorkUnit<IKernelJobRepository>(Fake.Of<IKernelJobRepository>((name, args) =>
        {
            if (name == nameof(IKernelJobRepository.InsertOutboxBatchAsync)) events += ((IReadOnlyList<OutboxMsgModel>)args[0]!).Count;
            return name == nameof(IKernelJobRepository.TryUpdateJobVersionAsync) ? true : name == nameof(IKernelJobRepository.GetArchivedClaimVersionAsync) ? 0L : null;
        })), new KernelOptions());
        quiet.BindClock(t => DateTime.UnixEpoch.AddSeconds(t), u => (int)(u - DateTime.UnixEpoch).TotalSeconds);
        await quiet.AddAsync(New("RMS-7"));
        bool changed = await quiet.TransitionAsync("RMS-7", 0, JobStatus.New, JobStatus.New, 1, j => j.Priority = 9);
        int same = events;
        await quiet.TryClaimAsync("RMS-7", 2, 1, 1);
        check(changed && same == 0 && events == 1 && quiet.Get("RMS-7")!.Priority == 9, $"改优先级：写成了，不多记事件；真的换状态才记（{same}、{events}）");

        // 重启后重数每台车“上次充到 100% 之后正常充完几次”，和运行中同一口径：看结束电量，不看作业号
        DateTime Hour(int h) => new(2026, 12, 25, h, 0, 0, DateTimeKind.Utc);
        ChargeEnd[] ends = [new(1, Hour(1), true, 95), new(1, Hour(2), true, 100), new(1, Hour(3), true, 95), new(1, Hour(4), false, 70), new(1, Hour(5), true, 96),
            new(2, Hour(1), true, 95), new(2, Hour(2), false, 100), new(3, Hour(1), true, 95), new(3, Hour(2), true, null)];
        var counting = new PersistentJobStore(new WorkUnit<IKernelJobRepository>(Fake.Of<IKernelJobRepository>((name, _) => name == nameof(IKernelJobRepository.GetChargeEndsAsync) ? ends.Reverse().ToList() : null)), new KernelOptions());
        var counts = await counting.LoadChargeCountsAsync();
        check(counts.GetValueOrDefault(1) == 2 && counts.GetValueOrDefault(2) == 0 && counts.GetValueOrDefault(3) == 2,
            "重启后的充电次数：充到 100% 以后重新数，被打断的不算次数、但充到了 100% 也清零：" + string.Join("，", counts.Select(x => $"车{x.Key} {x.Value} 次")));

        // 写库其实成功、回复丢了：以库里的为准接着走
        foreach (bool blind in new[] { false, true })   // blind = 当时连重读也失败，等下一次写才发现
        {
            KernelJobModel? row = null;
            bool lose = false, unreadable = false;
            void Lost() { if (!lose) return; lose = false; unreadable = blind; throw new TimeoutException("测试：写成了，回复丢了"); }
            var lossy = Fake.Of<IKernelJobRepository>((name, args) =>
            {
                switch (name)
                {
                    case nameof(IKernelJobRepository.GetJobForUpdateAsync):
                        if (unreadable) { unreadable = false; throw new TimeoutException("测试：读不到"); }
                        return row;
                    case nameof(IKernelJobRepository.InsertJobAsync):
                        row = (KernelJobModel)args[0]!; Lost(); return null;
                    case nameof(IKernelJobRepository.TryUpdateJobVersionAsync):
                        if (row!.job_version != (long)args[1]!) return false;
                        row = (KernelJobModel)args[0]!; Lost(); return true;
                    default: return null;
                }
            });
            var s3 = new PersistentJobStore(new WorkUnit<IKernelJobRepository>(lossy), new KernelOptions());
            s3.BindClock(t => DateTime.UnixEpoch.AddSeconds(t), u => (int)(u - DateTime.UnixEpoch).TotalSeconds);
            lose = true;
            try { await s3.AddAsync(New("RMS-5")); } catch (TimeoutException) { unreadable = false; await s3.AddAsync(New("RMS-5")); }
            check(s3.Get("RMS-5") is { Status: JobStatus.New, Version: 1 }, "建作业写成了、回复丢了：再入池时接着用库里那条，不会一直报已存在");
            await s3.TryClaimAsync("RMS-5", 1, 1, 0);
            lose = true;
            bool sent = await s3.TransitionAsync("RMS-5", 1, JobStatus.Claimed, JobStatus.Dispatched, 1);
            check(sent == !blind, blind ? "写成了、回复丢了、又读不到：先按失败处理" : "写成了、回复丢了：重读后按成功处理");
            if (blind) await s3.TransitionAsync("RMS-5", 1, JobStatus.Claimed, JobStatus.Dispatched, 2);
            check(s3.Get("RMS-5") is { Status: JobStatus.Dispatched, Version: 3 } && await s3.CompleteAsync("RMS-5", 1, 3) && row!.status == "Completed", "内存以库为准对齐，之后照常写库");
        }

        foreach (bool fail in new[] { false, true }) await StuckAsync(check, New, fail);
        await ReusedAsync(check);

        var mem = new InMemoryJobStore("s");
        await mem.AddAsync(New("RMS-1"));
        await mem.TryClaimAsync("RMS-1", 1, 1, 0);
        await mem.CompleteAsync("RMS-1", 1, 0);
        await mem.AddAsync(New("RMS-2"));
        await mem.TryClaimAsync("RMS-2", 1, 1, 600);
        check(mem.Get("RMS-1") is not null, "结束不到 10 分钟的作业留在内存");
        await mem.AddAsync(New("RMS-3"));
        await mem.TryClaimAsync("RMS-3", 1, 2, 601);
        check(mem.Get("RMS-1") is null && mem.Get("RMS-2") is not null, "结束满 10 分钟的作业清出内存，没结束的不动");

        // 设备指令号：3000~29000 循环，到上限回到 3000，跳过还在用的
        Instruction Ready(int id) => new() { Id = id, State = InstructionState.Ready };
        var (last, next, busy) = (Ready(26000), Ready(26001), Ready(52003));
        var sending = Fake.Of<IInstructionRepository>((name, _) => name == nameof(IInstructionRepository.GetInstructions)
            ? new[] { last, next, busy, new Instruction { Id = 1, Number = 3001, State = InstructionState.Sent }, new Instruction { Id = 2, Number = 7, State = InstructionState.Created } } : null);
        await ((IRequestHandler<AutoSendCommand>)new AutoSendCommandHandler(NullLogger<AutoSendCommandHandler>.Instance, Fake.Of<IServiceProvider>((_, _) => null), Fake.Of<ICommandBus>((_, _) => null),
            Fake.Of<IEventBus>((_, _) => null), Fake.Of<Kean.Domain.INotification>((_, _) => null), Fake.Of<AutoMapper.IMapper>((_, _) => null), Fake.Of<IDeviceRepository>((_, _) => null), sending)).Handle(new(), default);
        check((last.Number, next.Number, busy.Number) == (29000, 3000, 3002), $"设备指令号 3000~29000 循环，跳过在用的（{last.Number}、{next.Number}、{busy.Number}）");

        // 旧流程的任务号：重号时往后找，不会卡死
        var saved = new List<string>();
        var numbers = Fake.Of<IServiceProvider>((_, args) => (Type)args[0]! == typeof(IRMSTaskRepository)
            ? Fake.Of<IRMSTaskRepository>((name, a) => name == nameof(IRMSTaskRepository.GetRMSTaskNoAlreadyExist) && (long)a[0]! is 2999 or 1001 ? new[] { new RMSTasks() } : null)
            : Fake.Of<IDictDataRepRepository>((name, _) => name == nameof(IDictDataRepRepository.GetDictionaryValue) ? "2998" : null));
        var take = new Kean.Domain.Device.States.CommonOption(NullLogger<Kean.Domain.Device.States.CommonOption>.Instance).GetRmsTaskNo(numbers);
        check(await Task.WhenAny(take, Task.Delay(5000)) == take && take.Result == 1002, "旧流程取任务号：连着两个重号，到上限回头接着找");

        // 取四向车单：前一张和还没收尾的旧单同号，先不取，不挡住后面的单
        JObject Sent(int id, int number) => new() { ["TASK_ID"] = id, ["TASK_STATUS"] = nameof(InstructionState.Sent), ["TASK_NUMBER"] = number, ["TASK_START_DEVICE"] = "1801", ["TASK_END_DEVICE"] = "12006",
            ["TASK_START_COORD"] = "01-08-03", ["TASK_END_COORD"] = "01-08-05", ["TASK_BARCODE"] = "B" + id, ["TASK_LEVEL"] = 0, ["TASK_GROUP"] = id, ["TASK_ORDER"] = 0 };
        var (taken, running) = (new List<long>(), new List<int>());
        IRequestHandler<AutoGetManageTaskCommand> Intake() => new AutoGetManageTaskCommandHandler(NullLogger<AutoGetManageTaskCommandHandler>.Instance,
            Fake.Of<IInstructionRepository>((name, a) =>
            {
                if (name == nameof(IInstructionRepository.UpdateState)) { running.Add((int)a[0]!); return true; }
                return name == nameof(IInstructionRepository.GetFourVehicleInstruction) ? new[] { Sent(1, 3001), Sent(2, 3002) } : null;
            }), Fake.Of<IInterfaceService>((_, _) => null),
            Fake.Of<IRMSTaskRepository>((name, a) =>
            {
                if (name == nameof(IRMSTaskRepository.RMSInsertDeviceTask)) { taken.Add(((RMSTasks)a[0]!).Task_no); return true; }
                return name == nameof(IRMSTaskRepository.GetRMSTaskNoAlreadyExist) ? ((long)a[0]! == 3001 ? new[] { new RMSTasks() } : Array.Empty<RMSTasks>()) : null;
            }));
        for (var c = new AutoGetManageTaskCommand(); c != null; c = c.Next) await Intake().Handle(c, default);
        check(taken.SequenceEqual([3002L]) && running.SequenceEqual([2]), $"取四向车单：同号旧单还在的先不取，后面的照常取（取了 {string.Join("、", taken)}）");

        // 暂停派车：启动时读出停机前的状态
        foreach (bool paused in new[] { true, false })
        {
            var kernelStore = new PersistentKernelStore(new WorkUnit<IKernelRuntimeRepository>(Fake.Of<IKernelRuntimeRepository>((name, _) =>
                name == nameof(IKernelRuntimeRepository.GetSiteRuntimeAsync) ? new SiteRuntimeModel { site_id = "s", fencing_token = 1, paused = paused } : null)), new KernelOptions());
            await kernelStore.AcquireWriterAsync("w");
            check(kernelStore.Paused == paused, $"重启后读出停机前的派车状态：{(paused ? "暂停" : "没暂停")}");
        }

        foreach (bool whole in new[] { true, false })
        {
            check(await ManualAsync(true, 7, "RMS-1001", whole) is { Rejected: true, Writes: 0 }, $"内核停着、已派车：人工完成{(whole ? "整单" : "本段")}被拒，不写库");
            check(await ManualAsync(false, 7, "RMS-1001", whole) is { Rejected: true, Writes: 0 }, $"内核停着、已派车：取消{(whole ? "整单" : "本段")}被拒，不写库");
        }
        check(await ManualAsync(true, 0, "RMS-1001", true) is { Rejected: false, Status: 901 }, "内核停着、没派车：可以人工完成");
        check(await ManualAsync(false, 0, "RMS-1001", true) is { Rejected: false, Status: 900 }, "内核停着、没派车：可以取消整单");
        check(await ManualAsync(true, 7, null, true) is { Rejected: false, Status: 999 }, "没交给内核的旧任务：照旧可以人工完成");
    }

    /// <summary>内核没有运行时，在设备指令页完成 / 取消一张四向车单</summary>
    private static async Task<(bool Rejected, int Writes, int Status)> ManualAsync(bool complete, int rms, string? jobId, bool whole)
    {
        bool rejected = false; int writes = 0, status = 0;
        var row = new Instruction { Id = 5, Task = 88, Index = 1, Number = 1001, Type = InstructionType.LanewayVirtual, State = InstructionState.Sent };
        object? Write(string name, object?[] args) { if (!name.StartsWith("Get")) writes++; return null; }
        var bus = Fake.Of<ICommandBus>((name, _) => { rejected |= name == nameof(ICommandBus.Notify); return null; });
        var instructions = Fake.Of<IInstructionRepository>((name, args) => name switch
        {
            nameof(IInstructionRepository.GetInstruction) => row,
            nameof(IInstructionRepository.GetInstructions) => new[] { row },
            _ => Write(name, args),
        });
        var tasks = Fake.Of<IRMSTaskRepository>((name, args) =>
        {
            if (name == nameof(IRMSTaskRepository.GetRmsTaskByTaskNo)) return new RMSTasks { Task_no = 1001, Rms_Id = rms, job_id = jobId };
            if (name == nameof(IRMSTaskRepository.updateRmsStatusBayHand)) { status = (int)args[1]!; writes++; return true; }
            return Write(name, args);
        });
        var (devices, wms, cells) = (Fake.Of<IDeviceRepository>(Write), Fake.Of<IInterfaceService>(Write), Fake.Of<ICellCommonRepository>(Write));
        var kernel = Fake.Of<IKernelManualPort>((_, _) => null);   // 停着：IsActive、Manages 都是 false
        int id = whole ? -5 : 5;
        if (complete)
            await ((IRequestHandler<ManualCompleteCommand>)new ManualCompleteCommandHandler(NullLogger<ManualCompleteCommandHandler>.Instance, bus, devices, instructions, wms, tasks, cells, kernel)).Handle(new() { Id = id }, default);
        else
            await ((IRequestHandler<ManualDeleteCommand>)new ManualDeleteCommandHandler(NullLogger<ManualDeleteCommandHandler>.Instance, bus, devices, instructions, wms, tasks, cells, kernel)).Handle(new() { Id = id }, default);
        return (rejected, writes, status);
    }

    /// <summary>一张单的行在库里锁住：改它的一直等到有结果，别的单照改；认领先算占着单和车，别的改动写成了才算；fail = 最后没写进去</summary>
    private static async Task StuckAsync(Action<bool, string> check, Func<string, JobRecord> create, bool fail)
    {
        var rows = new System.Collections.Concurrent.ConcurrentDictionary<string, KernelJobModel>();
        var seqs = new System.Collections.Concurrent.ConcurrentQueue<long>();
        using var free = new ManualResetEventSlim();
        bool broken = fail;
        var store = new PersistentJobStore(new WorkUnit<IKernelJobRepository>(Fake.Of<IKernelJobRepository>((name, args) =>
        {
            switch (name)
            {
                case nameof(IKernelJobRepository.GetJobForUpdateAsync): return rows.GetValueOrDefault((string)args[1]!);
                case nameof(IKernelJobRepository.InsertOutboxBatchAsync): foreach (var m in (IReadOnlyList<OutboxMsgModel>)args[0]!) seqs.Enqueue(m.seq); return null;
                case nameof(IKernelJobRepository.InsertJobAsync) or nameof(IKernelJobRepository.OverwriteFinishedJobAsync): var add = (KernelJobModel)args[0]!; rows[add.job_id] = add; return null;
                case nameof(IKernelJobRepository.TryUpdateJobVersionAsync):
                    var row = (KernelJobModel)args[0]!;
                    if (row.job_id == "A") { free.Wait(); if (broken) throw new TimeoutException("测试：等锁超时"); }
                    if (rows[row.job_id].job_version != (long)args[1]!) return false;
                    rows[row.job_id] = row;
                    return true;
                default: return null;
            }
        })), new KernelOptions());
        store.BindClock(t => DateTime.UnixEpoch.AddSeconds(t), u => (int)(u - DateTime.UnixEpoch).TotalSeconds);
        foreach (string id in new[] { "A", "B", "C" }) await store.AddAsync(create(id));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var claiming = store.TryClaimAsync("A", 1, 1, 0);
        bool taken = store.Get("A") is { Status: JobStatus.Claimed, ClaimedBy: 1 } && rows["A"].status == "New" && store.IsSaving("A");
        bool again = (await store.TryClaimAsync("A", 1, 2, 0)).Success || (await store.TryClaimAsync("B", 1, 1, 0)).Success;
        bool other = (await store.TryClaimAsync("B", 1, 2, 0)).Success && await store.TransitionAsync("B", 1, JobStatus.Claimed, JobStatus.Dispatched, 1);
        await Task.Delay(400);
        bool still0 = !claiming.IsCompleted;
        check(still0 && taken && !again && other && sw.Elapsed.TotalSeconds < 2,
            "认领卡在库里：没有结果就一直不说成没成（不再 0.2 秒就当没成），单和车都先算被占、不能再认领，别的单照样认领、下发");
        free.Set();
        var claim = await claiming;
        check(claim.Success == !fail && (fail ? store.Get("A") is { Status: JobStatus.New, ClaimedBy: null, Version: 1 } && (await store.TryClaimAsync("C", 1, 1, 0)).Success : store.Get("A") is { Status: JobStatus.Claimed, ClaimedBy: 1 } && rows["A"].status == "Claimed"),
            fail ? "认领最后没写进去：单放回，车可以接别的单" : "认领写成了：就是这台车的");

        if (fail) { broken = false; await store.TryClaimAsync("A", 1, 3, 0); broken = true; }
        free.Reset();
        long version = store.Get("A")!.ClaimVersion;
        var moving = store.TransitionAsync("A", version, JobStatus.Claimed, JobStatus.Dispatched, 2);
        bool hidden = store.Get("A")!.Status == JobStatus.Claimed;
        bool done = await store.CompleteAsync("B", 1, 3);
        bool still = store.Get("A")!.Status == JobStatus.Claimed && store.Get("B")!.Status == JobStatus.Completed;
        free.Set();
        bool moved = await moving;
        check(moved == !fail && hidden && done && still && store.Get("A")!.Status == (fail ? JobStatus.Claimed : JobStatus.Dispatched) && rows["A"].status == store.Get("A")!.Status.ToString(),
            $"改状态卡在库里：写成前对外还是老样子，别的单写成也不把它带出去，{(fail ? "没写进去就退回原样" : "写成后才生效")}");
        broken = false;
        bool next = await store.CompleteAsync("A", version, 4);
        check(next && seqs.Distinct().Count() == seqs.Count && (await store.DrainAsync()).Count == 0, $"之后照常改（出箱号 {string.Join("、", seqs)} 不重复）");

        // 停机：等在写的有结果，没写成的说出是哪张单
        free.Reset();
        broken = fail;
        await store.AddAsync(create("D"));
        _ = store.TryClaimAsync("D", 1, 9, 5);
        await store.AddAsync(new JobRecord { JobId = "A", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, 1), Dropoff = new PoseGoal(1, 2), OrderTimeUtc = DateTime.UtcNow });
        _ = store.TryClaimAsync("A", 1, 8, 5);
        var drain = store.DrainAsync();
        await Task.Delay(100);
        bool waits = !drain.IsCompleted;
        free.Set();
        var left = await drain;
        check(waits && left.SequenceEqual(fail ? ["作业 A"] : Array.Empty<string>()), $"停机：一直等到在写的有结果，没写成的说出是哪张单（{string.Join("、", left)}）");
    }

    /// <summary>库里留着同号、没派过车的旧单（以前建成了、回复丢了，业务单又取消了）：新单用自己的起点、终点，不沿用旧的</summary>
    private static async Task ReusedAsync(Action<bool, string> check)
    {
        var old = new KernelJobModel
        {
            job_id = "RMS-9", kind = "Transport", status = "New", job_version = 3, claim_version = 2, segment = 1, pickup_layer = 1, pickup_cell_idx = 1, dropoff_layer = 1, dropoff_cell_idx = 2,
            order_time_utc = DateTime.UtcNow.AddDays(-3), status_since_utc = DateTime.UtcNow.AddDays(-3),
        };
        KernelJobModel row = old;
        var store = new PersistentJobStore(new WorkUnit<IKernelJobRepository>(Fake.Of<IKernelJobRepository>((name, args) =>
        {
            if (name == nameof(IKernelJobRepository.GetJobForUpdateAsync)) return row;
            if (name != nameof(IKernelJobRepository.TryUpdateJobVersionAsync)) return null;
            if (row.job_version != (long)args[1]!) return false;
            row = (KernelJobModel)args[0]!;
            return true;
        })), new KernelOptions());
        store.BindClock(t => DateTime.UnixEpoch.AddSeconds(t), u => (int)(u - DateTime.UnixEpoch).TotalSeconds);
        await store.AddAsync(new JobRecord { JobId = "RMS-9", Kind = IntentKind.Transport, Pickup = new PoseGoal(1, 5), Dropoff = new PoseGoal(1, 6), Priority = 7, OrderTimeUtc = DateTime.UtcNow });
        check(store.Get("RMS-9") is { Status: JobStatus.New, Priority: 7 } j && (j.Pickup.CellIdx, j.Dropoff.CellIdx) == (5, 6) && (row.pickup_cell_idx, row.dropoff_cell_idx) == (5, 6),
            $"任务号复用、库里留着旧的待派单：按新单的起点 {store.Get("RMS-9")!.Pickup.CellIdx}、终点 {store.Get("RMS-9")!.Dropoff.CellIdx} 做，不去旧货位");
        check((await store.TryClaimAsync("RMS-9", 1, 1, 0)).ClaimVersion == 3, "认领版本接着旧的往上加");
    }

    private sealed class WorkUnit<TRepo>(TRepo repo) : IBackgroundWorkUnit<TRepo>
    {
        public Task<T> Execute<T>(Func<TRepo, Task<T>> work, bool replayable = false, CancellationToken ct = default) => work(repo);
        public Task Execute(Func<TRepo, Task> work, bool replayable = false, CancellationToken ct = default) => work(repo);
        public T ExecuteSync<T>(Func<TRepo, Task<T>> work, bool replayable = false) => work(repo).GetAwaiter().GetResult();
        public void ExecuteSync(Func<TRepo, Task> work, bool replayable = false) => work(repo).GetAwaiter().GetResult();
    }
}

/// <summary>接口替身：按方法名给返回值，null = 默认值；异步方法自动包成已完成的 Task</summary>
public class Fake : DispatchProxy
{
    private Func<string, object?[], object?> _answer = (_, _) => null;

    public static T Of<T>(Func<string, object?[], object?> answer) where T : class
    {
        var p = Create<T, Fake>();
        ((Fake)(object)p)._answer = answer;
        return p;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? args)
    {
        var value = _answer(m!.Name, args ?? []);
        var type = m.ReturnType;
        if (type == typeof(Task)) return Task.CompletedTask;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
        {
            var inner = type.GetGenericArguments()[0];
            value ??= inner.IsValueType ? Activator.CreateInstance(inner)
                : inner.IsGenericType && inner.GetGenericTypeDefinition() == typeof(IEnumerable<>) ? Array.CreateInstance(inner.GetGenericArguments()[0], 0) : null;
            return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner).Invoke(null, [value]);
        }
        return value ?? (type.IsValueType && type != typeof(void) ? Activator.CreateInstance(type) : null);
    }
}
