using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Types = Kean.Domain.Device.Vehicles.Galaxis.GalaxisCodec.TaskTypes;

/// <summary>第六轮第 4 轮：人停用车、停用提升机的命令，已并进全套。参数 round6-4 单独跑</summary>
static partial class PickupTests
{
    /// <summary>走完已放行的路就停，重启以后还停用；启用后自己接着做。正在取货时停用的，取完要人点重发（用户 2026-12-31 定：人停用的转人工）</summary>
    public static async Task Round64Async(Action<bool, string> check)
    {
        await LiftCommandAsync(check);
        foreach (string when in new[] { "派单前", "去取货路上", "正在取货", "送货路上", "正在放货" })
            foreach (bool restart in new[] { false, true })
            {
                await using var s = new Site();
                await s.StartAsync();
                VehicleView Car() => s.Runtime.QueryAsync().Result.Vehicles[0];
                s.Car.Goods.Add(Start);
                await s.Runtime.SetGoodsStateAsync(Start, true);
                if (when == "派单前") await s.IdleAsync();
                else
                {
                    s.Table.Add(1, Start, End);
                    s.Car.Hold = when switch { "去取货路上" => t => t is not (Types.Lift or Types.Lower), "正在取货" => t => t == Types.Lift, "送货路上" => t => t is not (Types.Lift or Types.Lower) && s.Car.Raised, _ => t => t == Types.Lower };
                    await s.RunUntilAsync(() => s.Car.Holding);
                    await s.RunAsync(5);
                }

                await s.Runtime.ManualAsync(new ManualCommand.EnterMaintenance(Car().RmsId, "人工停用", "测试"));
                if (when == "派单前") s.Table.Add(1, Start, End);
                s.Car.Hold = null;   // 手上的、已放行的照常走完
                if (restart) { await s.RunAsync(20); await s.RestartAsync(); }
                await s.RunAsync(100);
                int at = s.Car.Cell;
                await s.RunAsync(100);
                bool still = Car().State == VehicleState.Maintenance && s.Car.Cell == at;
                await s.Runtime.ManualAsync(new ManualCommand.ExitMaintenance(Car().RmsId, "测试"));
                bool hand = when == "正在取货";
                try { await s.RunUntilAsync(() => hand ? Car() is { State: VehicleState.Idle, IdleConfirmed: true } : s.Table.Done.Contains(1)); } catch (InvalidOperationException) { }
                check(still && (hand ? s.Job is { Status: JobStatus.ManualRequired } && s.Car.Raised : s.Car.Goods.SetEquals([End])),
                    $"{when}停用{(restart ? "、再重启" : "")}：走完已放行的路就停，一直停用；启用后{(hand ? "等人点重发" : "自己做完")}（{s.Job?.Status}，货在 {string.Join("、", s.Car.Goods)}）");
            }
    }

    /// <summary>页面停用、启用提升机转来的命令：内核跟着停用、启用，再点一次不出错；内核清单里没有的提升机照样算成功；记操作</summary>
    private static async Task LiftCommandAsync(Action<bool, string> check)
    {
        await using var s = new Site(lift: true);
        await s.StartAsync();
        int Stopped() => s.Runtime.QueryAsync().Result.Leases.Count(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Lift);
        Task<(bool Done, string Message)> Do(KernelManualAction a, string id = "15001") => s.HandleAsync(new KernelManualCommand { Action = a, Cell = id, Operator = "shk" });
        var off = await Do(KernelManualAction.DisableLift);
        int n1 = Stopped();
        var twice = await Do(KernelManualAction.DisableLift);
        var on = await Do(KernelManualAction.EnableLift);
        int n2 = Stopped();
        var other = await Do(KernelManualAction.DisableLift, "15099");
        check(off.Done && n1 == 1 && twice.Done && on.Done && n2 == 0 && other.Done && Stopped() == 0 && s.Ops.Count == 4 && s.Ops.All(o => o is { TargetType: "device", Operator: "shk" }),
            $"停用、启用提升机：内核跟着变（{off.Message}；{twice.Message}；{on.Message}；{other.Message}），记了 {s.Ops.Count} 条操作");
    }
}
