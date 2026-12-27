using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Types = Kean.Domain.Device.Vehicles.Galaxis.GalaxisCodec.TaskTypes;

/// <summary>人工取消先写 900 再收车；任务号循环使用时不绑到旧单；解绑、重做只用点一次</summary>
static partial class PickupTests
{
    /// <summary>内核存储：选中的写先等 Hangs 给的任务完成。其余当场写成</summary>
    public class SlowKernelStore : System.Reflection.DispatchProxy
    {
        private IKernelStore _inner = null!; private Func<string, Task?> _hangs = null!;
        public static IKernelStore Of(IKernelStore inner, Func<string, Task?> hangs)
        {
            var p = Create<IKernelStore, SlowKernelStore>();
            (((SlowKernelStore)(object)p)._inner, ((SlowKernelStore)(object)p)._hangs) = (inner, hangs);
            return p;
        }
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
        {
            return m!.ReturnType == typeof(Task) && _hangs(m.Name) is { } wait ? LaterAsync() : m.Invoke(_inner, args);
            async Task LaterAsync() { await wait; await (Task)m.Invoke(_inner, args)!; }
        }
    }

    public static Task CancelOrderAsync(Action<bool, string> check)
    {
        static async Task<Site> BeginAsync(Faults? faults = null) { var s = new Site(faults: faults); await s.StartAsync(); s.Car.Goods.Add(Start); await s.Runtime.SetGoodsStateAsync(Start, true); s.Table.Add(1, Start, End); return s; }
        return RunCasesAsync(
        [
            async () =>
            {
                await using var s = await BeginAsync();
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Dispatched } && s.Table.Status(1) == 1);
                JobStatus? at = null;
                s.Table.OnProgress = status => { if (status == 900) at = s.Job!.Status; return Task.CompletedTask; };
                var r = await s.CancelByHandAsync();
                check(at == JobStatus.Dispatched && r != CancelJobState.Rejected, $"人工取消：写 900 时作业还没动，写成了才收车（写 900 时 {at}，{r}）");
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Cancelled } && !s.Table.Has(1));
                check(s.Car.Goods.SetEquals([Start]), "取消完：货留在起点，业务单结束");
                check(s.Table.CancelNotes is ["取消人：tester"], $"取消人和 900 一起写进业务单，收尾时带进历史（{string.Join("，", s.Table.CancelNotes)}）");
                // 取消做到一半重启：业务单上记着是谁取消的，不靠内存
                s.Table.Add(2, Start, End, 900);
                s.Table.Set(2, r => r with { Remark = "取消人：wang" });
                await s.RunUntilAsync(() => !s.Table.Has(2));
                check(s.Table.CancelNotes[^1] == "取消人：wang", "重启后接着取消：取消人从业务单上取，不会丢");
            },
            async () =>
            {
                await using var s = await BeginAsync();
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Dispatched } && s.Table.Status(1) == 1);
                s.Table.OnProgress = status => status == 900 ? throw new TimeoutException("测试：写不进") : Task.CompletedTask;
                s.Table.BeforeProgress = () => throw new TimeoutException("测试：写不进");
                var r = await s.CancelByHandAsync();
                bool kept = s.Job is { Status: JobStatus.Dispatched } && s.Table.Status(1) < 900;
                s.Table.BeforeProgress = null; s.Table.OnProgress = null;
                check(r == CancelJobState.Rejected && kept, $"900 写不进：不取消，告诉人再点（{r}）");
                await s.RunUntilAsync(() => s.Table.Done.Contains(1));
                check(s.Car.Goods.SetEquals([End]), "没取消成的单照常做完，不会卡住");
            },
            // 900 还在写，车刚好到了起点：不发取货指令，写成以后照样取消
            async () =>
            {
                await using var s = await BeginAsync();
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.Dispatched } && s.Table.Status(1) == 1);
                var gate = new TaskCompletionSource();
                s.Table.BeforeProgress = () => gate.Task;
                var cancel = s.CancelByHandAsync();
                await s.RunUntilAsync(() => s.Car.Cell == Start);
                await s.RunAsync(20);
                bool lifted = s.Car.Done.Contains(Types.Lift);
                s.Table.BeforeProgress = null;
                gate.SetResult();
                var r = await cancel;
                await s.RunUntilAsync(() => !s.Table.Has(1));
                check(!lifted && r != CancelJobState.Rejected && !s.Car.Raised && s.Car.Goods.SetEquals([Start]), $"900 写得慢、车已经到起点：等的时候不取货，写成后取消（{r}）");
            },
            // 作业建好了、业务单还没绑上作业号时取消，再重启
            async () =>
            {
                await using var s = await BeginAsync(new Faults(1));
                s.Coordinator.DispatchPaused = true;
                s.Table.BindFails = true;
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.New });
                var r = await s.CancelByHandAsync();
                bool marked = !s.Table.Has(1) || s.Table.Status(1) == 900;
                await s.RestartAsync();
                s.Table.BindFails = false;
                await s.RunUntilAsync(() => !s.Table.Has(1));
                await s.RunAsync(20);
                check(r != CancelJobState.Rejected && marked && !s.Car.Done.Contains(Types.Lift) && s.Car.Goods.SetEquals([Start]), $"还没绑上作业号就取消：业务单照样写成 900，重启后不再派（{r}）");
            },
            // 上一张单驮着货、业务行没了；同号又来了新单
            async () =>
            {
                await using var s = await BeginAsync();
                s.Car.Hold = t => t == Types.Lower;
                await s.RunUntilAsync(() => s.Car.Holding);
                s.Table.Drop(1);
                await s.RunAsync(10);
                s.Table.Add(1, Far, End);
                s.Table.Set(1, r => r with { CreateTime = DateTime.Now.AddMinutes(5) });
                await s.RunAsync(30);
                check(s.Table.Job(1) == "RMS-1-100001" && s.Job is { Status: JobStatus.New } && s.Store.Get("RMS-1-1") is { Segment: 2 } old && old.Pickup.CellIdx == Start,
                    $"同号的上一张单没结束：新单建自己的作业，不绑到旧作业上、也不用等它（绑了 {s.Table.Job(1)}）");
            },
            // 解绑时要先关旧认领，关闭记录写得慢
            async () =>
            {
                await using var s = await BeginAsync();
                s.Car.Hold = t => t == Types.Lift;
                await s.RunUntilAsync(() => s.Car.Holding);
                await s.RunAsync(5);
                s.Car.PowerCycle();
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
                s.Car.Hold = null;
                await s.IdleAsync();
                int writes = 0;
                s.KernelHangs = name => { if (!name.Contains("Fence")) return null; writes++; return Task.Delay(300); };
                var r = await s.UnbindAsync(true);
                check(r.Done && writes > 0 && s.Job is { Status: JobStatus.New }, $"关闭记录写得慢：解绑点一次就成（{r.Message}）");
                await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            },
            async () =>
            {
                await using var s = await BeginAsync();
                s.Car.Hold = t => t == Types.Lift;
                await s.RunUntilAsync(() => s.Car.Holding);
                await s.RunAsync(5);
                s.Car.PowerCycle();
                await s.RunUntilAsync(() => s.Job is { Status: JobStatus.ManualRequired });
                s.Car.Hold = null;
                await s.IdleAsync();
                s.KernelHangs = name => name.Contains("Fence") ? Task.Delay(300) : null;
                var r = await s.ResendAsync(false);
                check(r.Done, $"关闭记录写得慢：重做取货点一次就成（{r.Message}）");
                await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            },
        ]);
    }
}
