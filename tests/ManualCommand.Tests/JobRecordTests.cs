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

        // 暂停派车：启动时读出停机前的状态
        foreach (bool paused in new[] { true, false })
        {
            var kernelStore = new PersistentKernelStore(new WorkUnit<IKernelRuntimeRepository>(Fake.Of<IKernelRuntimeRepository>((name, _) =>
                name == nameof(IKernelRuntimeRepository.GetSiteRuntimeForUpdateAsync) ? new SiteRuntimeModel { site_id = "s", fencing_token = 1, paused = paused } : null)), new KernelOptions());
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
