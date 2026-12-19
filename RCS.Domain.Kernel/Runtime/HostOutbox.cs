using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

using System.Threading.Channels;

/// <summary>
/// 有序外发通道（宿主接入机制，迁移方案 §5-C-7 / C-14）：许可推送（宿主异步模式下）、审计事件、告警都在循环线程上按产生顺序写入同一条通道，
/// 由一个独立发布任务逐条回调宿主；循环线程从不直接回调宿主代码，宿主回调慢也不拖住调度。
/// 订阅者 / 端口异常隔离：推送订阅者异常经 reportFault 记告警；审计端口异常只在连续失败的第一次告警，成功一次即清零。
/// 2026-12-09 DDD 重构自 SiteRuntime.Host 抽出（线程 / 通道属基础设施），逻辑不变。
/// </summary>
internal sealed class HostOutbox
{
    /// <summary>有序外发通道里的一项：许可推送 / 审计事件 / 告警 / 告警复位四选一</summary>
    private sealed record HostItem(PermitPush? Push, KernelAuditEvent? AuditEvent, Alarm? AlarmItem, AlarmClear? Clear = null);
    private sealed record AlarmClear(int? RmsId, AlarmKind? Kind, DateTime Utc);

    // 只有循环线程写（单写者），发布任务单读，所以顺序 = 内核产生顺序
    private readonly Channel<HostItem> _out =
        Channel.CreateUnbounded<HostItem>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    // 可选审计外发端口，为空时审计 / 告警只留在内存环形缓冲
    private readonly IKernelAuditSink? _sink;
    private readonly Action<PermitPush> _publishPush;
    // 故障上报：(载荷, 车号, 告警文本, 输入名)；由 SiteRuntime 投递进收件箱记告警（不在发布线程改内核状态）
    private readonly Action<object, int?, string, string> _reportFault;
    // 审计端口连续失败计数：只在一轮连续失败的第一次告警，避免"告警写失败 → 再告警 → 再写失败"自激
    private int _sinkFailStreak;

    public HostOutbox(IKernelAuditSink? sink, Action<PermitPush> publishPush, Action<object, int?, string, string> reportFault)
    {
        _sink = sink;
        _publishPush = publishPush;
        _reportFault = reportFault;
    }

    /// <summary>需要时启动有序外发任务：宿主异步模式（推送走通道）或接了审计端口</summary>
    public void Start(bool hostedAsyncMode)
    {
        if (hostedAsyncMode || _sink != null) _ = Task.Run(PublishAsync);
    }

    /// <summary>审计事件进外发通道（循环线程调用；未接审计端口时什么也不做）</summary>
    public void EmitAudit(KernelAuditEvent e)
    {
        if (_sink != null) _out.Writer.TryWrite(new HostItem(null, e, null));
    }

    /// <summary>告警进外发通道（循环线程调用；未接审计端口时什么也不做）</summary>
    public void EmitAlarm(Alarm a)
    {
        if (_sink != null) _out.Writer.TryWrite(new HostItem(null, null, a));
    }

    /// <summary>告警复位进外发通道（与告警同一条通道，复位不会跑到告警前面）</summary>
    public void EmitAlarmClear(int? rmsId, AlarmKind? kind, DateTime utc)
    {
        if (_sink != null) _out.Writer.TryWrite(new HostItem(null, null, null, new AlarmClear(rmsId, kind, utc)));
    }

    /// <summary>许可推送按循环处理顺序写进外发通道（宿主异步模式）</summary>
    public void EnqueuePushes(List<PermitPush>? pushes)
    {
        if (pushes != null)
            foreach (var p in pushes) _out.Writer.TryWrite(new HostItem(p, null, null));
    }

    /// <summary>关闭通道：已排队的推送 / 审计 / 告警发完后发布任务退出</summary>
    public void Complete() => _out.Writer.TryComplete();

    private async Task PublishAsync()
    {
        await foreach (var item in _out.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            if (item.Push is { } p)
            {
                try { _publishPush(p); }
                catch (Exception ex) { _reportFault(p, p.RmsId, $"许可推送订阅者异常（已隔离）：{ex.Message}", "PermitPushFault"); }
                continue;
            }
            if (_sink == null) continue;
            try
            {
                if (item.AuditEvent is { } e) await _sink.WriteAuditAsync(e).ConfigureAwait(false);
                else if (item.AlarmItem is { } a) await _sink.WriteAlarmAsync(a).ConfigureAwait(false);
                else if (item.Clear is { } c) await _sink.ClearAlarmsAsync(c.RmsId, c.Kind, c.Utc).ConfigureAwait(false);
                _sinkFailStreak = 0;
            }
            catch (Exception ex)
            {
                if (_sinkFailStreak++ == 0)
                    _reportFault(item, null, $"审计外发端口写入失败（已隔离，后续连续失败不再重复告警）：{ex.Message}", "AuditSinkFault");
            }
        }
    }
}
