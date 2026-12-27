using System.Collections.Concurrent;

namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 拿着锁做事、中途要等库时用：不占着锁等，先放开；库有了结果，重新拿锁马上接着做。没有等待时限，一次写、一次读多久算失败由 SQL 限时（StoreTimeoutMs）定。
/// 键 = 作业号、请求号等，用来查这件事还在不在等、办完没有。派车执行器、业务桥接各用一个。
/// </summary>
/// <param name="locked">拿锁做一件事</param>
/// <param name="failed">接着做的时候出了错：只记下来，不影响别的单</param>
internal sealed class FollowUps(Func<Func<Task>, Task> locked, Action<Exception> failed)
{
    private sealed class Entry
    {
        public int Waiting, Running;   // 还在等结果的、正在接着做的，各几件
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>这个键还有事在等结果</summary>
    public bool Busy(string? key) => key is not null && _entries.TryGetValue(key, out var e) && e.Waiting > 0;

    /// <summary>等这个键的事都办完；不能拿着锁等</summary>
    public async Task WhenDoneAsync(string? key)
    {
        while (key is not null && _entries.TryGetValue(key, out var e)) await e.Done.Task.ConfigureAwait(false);
    }

    /// <summary>wait 有结果了（写成、没写成都算）重新拿锁做 then，结果由 then 自己看。拿着锁调用，马上返回</summary>
    public void Add(string key, Task wait, Func<Task> then)
    {
        var e = _entries.GetOrAdd(key, _ => new Entry());
        e.Waiting++;
        _ = LaterAsync();

        async Task LaterAsync()
        {
            await Task.WhenAny(wait).ConfigureAwait(false);
            _ = wait.Exception;   // then 可能不再看它（停机），这里先看过，不算没人管的异常
            await locked(async () =>
            {
                e.Waiting--;
                e.Running++;
                try { await then().ConfigureAwait(false); }
                catch (Exception ex) { failed(ex); }
                finally
                {
                    e.Running--;
                    if (e.Waiting + e.Running == 0) { _entries.TryRemove(key, out _); e.Done.TrySetResult(); }
                }
            }).ConfigureAwait(false);
        }
    }
}

/// <summary>要用的指令记录还在读：这一步先不做，读完从头再来（见 DispatchCoordinator.TasksAsync）</summary>
internal sealed class NotReadYetException(Task read) : Exception("指令记录还在读")
{
    public Task Read { get; } = read;
}
