namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 循环线程上调用外部 I/O 的限时等待：超时抛 TimeoutException，交给各调用点既有的"结果未知 / 写失败"出口；
/// 0 = 不限时。超时后迟到的异常被观察掉，不会成为未观察异常；正常完成时抛出实现自己的原始异常（不包 AggregateException）。
/// </summary>
internal static class BoundedWait
{
    /// <summary>设备端口（下发 / 取消 / 补报 / 作废）：把超时令牌传给实现，最多等 ms</summary>
    public static async Task DeviceAsync(Func<CancellationToken, Task> call, string what, int ms)
    {
        if (ms <= 0) { await call(CancellationToken.None).ConfigureAwait(false); return; }
        using var cts = new CancellationTokenSource(ms);
        var t = call(cts.Token);
        if (!t.IsCompleted)
        {
            using var delayCts = new CancellationTokenSource();
            var delay = Task.Delay(ms, delayCts.Token);
            if (await Task.WhenAny(t, delay).ConfigureAwait(false) != t)
            {
                ObserveLate(t);
                throw new TimeoutException($"设备端口{what}超过 {ms}ms 未返回（端口实现不得等待设备回执，见 IVehicleCommandPort 契约）");
            }
            delayCts.Cancel();
        }
        await t.ConfigureAwait(false);
    }

    /// <summary>启动时等库：最多等 ms</summary>
    public static async Task<T> StoreAsync<T>(Task<T> t, string what, int ms)
    {
        if (ms <= 0 || t.IsCompleted) return await t.ConfigureAwait(false);
        using var delayCts = new CancellationTokenSource();
        var delay = Task.Delay(ms, delayCts.Token);
        if (await Task.WhenAny(t, delay).ConfigureAwait(false) != t)
        {
            ObserveLate(t);
            throw new TimeoutException($"{what}超过 {ms}ms 未完成");
        }
        delayCts.Cancel();
        return await t.ConfigureAwait(false);
    }

    private static void ObserveLate(Task t) =>
        _ = t.ContinueWith(x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
}
