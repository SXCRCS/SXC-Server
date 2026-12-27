using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 逐步、逐台车处理时用：出错只跳过这一步、这一台车，下一拍再试，不带累别的步骤和别的车。
/// 同一个原因只记一次日志；同一步连续出错满 1 分钟写进报警（和派车层同一口径）。只在循环线程上调用。
/// </summary>
internal sealed class StepGuard(IClock clock, KernelJournal journal)
{
    private static readonly TimeSpan AlarmAfter = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FineAfter = TimeSpan.FromSeconds(10);   // 有的步骤隔几拍才真做一次：这么久没再出错才算好了
    private readonly Dictionary<(string Step, int? RmsId), (DateTime Since, DateTime Last, string Why, bool Told)> _faults = new();

    /// <summary>做一步，返回做成没有。rmsId 为空 = 不属于某一台车</summary>
    public async Task<bool> RunAsync(string step, int? rmsId, Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (Exception ex) { return Failed(step, rmsId, ex); }
        return Done(step, rmsId);
    }

    /// <summary>同上，不用等的</summary>
    public bool Run(string step, int? rmsId, Action work)
    {
        try { work(); }
        catch (Exception ex) { return Failed(step, rmsId, ex); }
        return Done(step, rmsId);
    }

    /// <summary>不是当场做完的步骤（写库），有结果了来报：ex = 出的错，规则同上；为空 = 做成了，马上清掉</summary>
    public void Report(string step, int? rmsId, Exception? ex)
    {
        if (ex is null) _faults.Remove((step, rmsId));
        else Failed(step, rmsId, ex);
    }

    public void Clear() => _faults.Clear();

    private bool Done(string step, int? rmsId)
    {
        if (_faults.Count > 0 && _faults.TryGetValue((step, rmsId), out var f) && clock.UtcNow - f.Last >= FineAfter) _faults.Remove((step, rmsId));
        return true;
    }

    private bool Failed(string step, int? rmsId, Exception ex)
    {
        string why = ex.GetBaseException().Message, who = rmsId is int r ? $"车{r} " : "";
        var now = clock.UtcNow;
        bool again = _faults.TryGetValue((step, rmsId), out var old) && now - old.Last < AlarmAfter;   // 隔了很久又出错的，不算连续
        if (!again || old.Why != why) journal.Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, rmsId, $"{who}{step}时出错，先跳过，下一拍再试，不影响别的车：{why}");
        var since = again ? old.Since : now;
        bool told = again && old.Told;
        if (!told && now - since >= AlarmAfter)
        {
            told = true;
            journal.Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, rmsId, $"{who}{step}时一直出错，已持续 {(int)(now - since).TotalMinutes} 分钟，系统会一直自动重试，请检查数据库、网络：{why}");
        }
        _faults[(step, rmsId)] = (since, now, why, told);
        return false;
    }
}
