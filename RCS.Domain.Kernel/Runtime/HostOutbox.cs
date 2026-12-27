using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

using System.Threading.Channels;

/// <summary>
/// 有序外发通道（宿主接入机制），两条各发各的：许可推送（宿主异步模式下）一条；审计事件、告警、告警复位一条。
/// 都在循环线程上按产生顺序写入，各由一个独立发布任务逐条回调宿主；循环线程从不直接回调宿主代码，宿主回调慢不拖住调度，审计写库慢也不拖住放行。
/// 订阅者 / 端口异常隔离：推送订阅者异常经 reportFault 记告警；审计端口异常只在连续失败的第一次告警，成功一次即清零。
/// </summary>
internal sealed class HostOutbox(IKernelAuditSink? sink, Action<PermitPush> publishPush, Action<object, int?, string> reportFault)
{
    /// <summary>审计通道里的一项：审计事件 / 告警 / 告警复位三选一</summary>
    private sealed record AuditItem(KernelAuditEvent? AuditEvent, Alarm? AlarmItem, AlarmClear? Clear = null);
    private sealed record AlarmClear(int? RmsId, AlarmKind? Kind, DateTime Utc);

    // 只有循环线程写（单写者），每条由自己的发布任务单读，所以同一条里的顺序 = 内核产生顺序
    private readonly Channel<PermitPush> _pushes =
        Channel.CreateUnbounded<PermitPush>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    private readonly Channel<AuditItem> _audits =
        Channel.CreateUnbounded<AuditItem>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    // 可选审计外发端口，为空时审计 / 告警只留在内存环形缓冲
    private readonly IKernelAuditSink? _sink = sink;
    private readonly Action<PermitPush> _publishPush = publishPush;
    // 故障上报：(载荷, 车号, 告警文本)；由 SiteRuntime 投递进收件箱记告警（不在发布线程改内核状态）
    private readonly Action<object, int?, string> _reportFault = reportFault;
    // 审计端口连续失败计数：只在一轮连续失败的第一次告警，避免"告警写失败 → 再告警 → 再写失败"自激
    private int _sinkFailStreak;

    /// <summary>需要哪条就启动哪条的发布任务：宿主异步模式才走推送通道，接了审计端口才走审计通道</summary>
    public void Start(bool hostedAsyncMode)
    {
        if (hostedAsyncMode) _ = Task.Run(PublishPushesAsync);
        if (_sink is { } sink) _ = Task.Run(() => PublishAuditsAsync(sink));
    }

    /// <summary>审计事件进审计通道（循环线程调用；未接审计端口时什么也不做）</summary>
    public void EmitAudit(KernelAuditEvent e)
    {
        if (_sink != null) _audits.Writer.TryWrite(new AuditItem(e, null));
    }

    /// <summary>告警进审计通道（循环线程调用；未接审计端口时什么也不做）</summary>
    public void EmitAlarm(Alarm a)
    {
        if (_sink != null) _audits.Writer.TryWrite(new AuditItem(null, a));
    }

    /// <summary>告警复位进审计通道（与告警同一条通道，复位不会跑到告警前面）</summary>
    public void EmitAlarmClear(int? rmsId, AlarmKind? kind, DateTime utc)
    {
        if (_sink != null) _audits.Writer.TryWrite(new AuditItem(null, null, new AlarmClear(rmsId, kind, utc)));
    }

    /// <summary>许可推送按循环处理顺序写进推送通道（宿主异步模式）</summary>
    public void EnqueuePushes(List<PermitPush>? pushes)
    {
        if (pushes != null)
            foreach (var p in pushes) _pushes.Writer.TryWrite(p);
    }

    /// <summary>关闭两条通道：各自排队的发完后发布任务退出</summary>
    public void Complete()
    {
        _pushes.Writer.TryComplete();
        _audits.Writer.TryComplete();
    }

    private async Task PublishPushesAsync()
    {
        await foreach (var p in _pushes.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { _publishPush(p); }
            catch (Exception ex) { _reportFault(p, p.RmsId, $"许可推送订阅者异常（已隔离）：{ex.Message}"); }
        }
    }

    private async Task PublishAuditsAsync(IKernelAuditSink sink)
    {
        // 没写进库的告警、复位留在这里，下一条来的时候先补它们，次序不变；审计只供排查，写不进就丢
        var left = new Queue<AuditItem>();
        await foreach (var item in _audits.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            left.Enqueue(item);
            await WriteLeftAsync().ConfigureAwait(false);
        }
        await WriteLeftAsync().ConfigureAwait(false);   // 要停了，剩下的最后补一次

        async Task WriteLeftAsync()
        {
            while (left.TryPeek(out var next))
            {
                try
                {
                    if (next.AuditEvent is { } e) await sink.WriteAuditAsync(e).ConfigureAwait(false);
                    else if (next.AlarmItem is { } a) await sink.WriteAlarmAsync(a).ConfigureAwait(false);
                    else if (next.Clear is { } c) await sink.ClearAlarmsAsync(c.RmsId, c.Kind, c.Utc).ConfigureAwait(false);
                    _sinkFailStreak = 0;
                }
                catch (Exception ex)
                {
                    if (_sinkFailStreak++ == 0)
                        _reportFault(next, null, $"审计外发端口写入失败（已隔离，后续连续失败不再重复告警；告警和复位留着，下一条来时先补）：{ex.Message}");
                    if (next.AuditEvent is null) return;
                }
                left.Dequeue();
            }
        }
    }
}
