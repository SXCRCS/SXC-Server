using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Types = Kean.Domain.Device.Vehicles.Galaxis.GalaxisCodec.TaskTypes;
/// <summary>接单（第六轮第 1 轮）：作业建好了、作业号没写回业务单，这时重启</summary>
static partial class PickupTests
{
    public static Task IntakeAsync(Action<bool, string> check) => RunCasesAsync(
    [
        async () =>
        {
            await using var s = new Site(faults: new Faults(1));
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Coordinator.DispatchPaused = true;
            s.Table.BindFails = true;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.New });
            await s.RestartAsync();
            s.Table.BindFails = false;
            await s.RunUntilAsync(() => s.Table.Job(1) is not null);
            int jobs = s.Store.All().Count(j => j.JobId.StartsWith("RMS-1-"));
            await s.RunUntilAsync(() => !s.Table.Has(1));
            await s.RunAsync(20);
            check(jobs == 1 && s.Car.Done.Count(t => t == Types.Lift) == 1 && s.Car.Done.Count(t => t == Types.Lower) == 1 && s.Car.Goods.SetEquals([End]), $"作业建好、作业号没写回就重启：补绑到原来的作业，只有 {jobs} 个作业，取放各一次");
        },
        async () =>
        {
            // 车已经派出去了，作业号还是写不上
            await using var s = new Site(faults: new Faults(1));
            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.BindFails = true;
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Dispatched });
            await s.RestartAsync();
            await s.RunAsync(10);
            s.Table.BindFails = false;
            await s.RunUntilAsync(() => !s.Table.Has(1));
            await s.RunAsync(20);
            check(s.Car.Done.Count(t => t == Types.Lift) == 1 && s.Car.Done.Count(t => t == Types.Lower) == 1 && s.Car.Goods.SetEquals([End]), "车派出去了、作业号还没写回就重启：接着做完，取放各一次");
        },
    ]);
}
