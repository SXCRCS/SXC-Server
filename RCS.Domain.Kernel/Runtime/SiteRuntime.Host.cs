using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

// 生产宿主接入用的内核机制：
// ① 有序外发通道——许可推送（宿主异步模式下）一条，审计事件、告警一条，各按产生顺序由自己的发布任务回调宿主，审计写库慢不拖住放行（见 HostOutbox）；
// ② 设备端口与落库的限时等待——超时按"结果未知 / 写失败"走内核既有的冻结与对账出口（见 BoundedWait）；
// ③ 写权（见 WriterFence）。
public sealed partial class SiteRuntime {

    // 有序外发通道（构造函数第一步创建：Raise → EmitAlarm 依赖它）
    private readonly HostOutbox _host;
    // 快照版本号（BuildSnapshot 原子加一）
    private long _snapshotVersion;
    // 写权令牌、fail-closed 标志
    private readonly WriterFence _fence = new();

    /// <summary>推送订阅者 / 外发通道的故障上报：投递进收件箱记 Warning 告警（不在发布线程改内核状态）</summary>
    private void ReportHostFault(object payload, int? rmsId, string message) =>
        Post(payload, () => { Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, rmsId, message); return Task.CompletedTask; });

    /// <summary>构造末尾由 StartLoop 调用：需要时启动有序外发任务（与快照发布任务相互独立）</summary>
    private void StartHostPublisher() => _host.Start(_cfg.HostedAsyncMode);

    /// <summary>
    /// 宿主异步模式下，把本条消息产生的许可推送按循环处理顺序写进推送通道，由发布任务统一发布；
    /// 返回 true 表示已接管（调用方不再在等待方线程发布）。同步模式返回 false，由调用方线程发布
    /// </summary>
    private bool RoutePushesToHost(List<PermitPush>? pushes) {
        if (!_cfg.HostedAsyncMode) return false;
        _host.EnqueuePushes(pushes);
        return true;
    }

    /// <summary>写权实例标识（写进 site_runtime.writer_instance_id，只用于审计 / 交接告警）；宿主可在 Recover 前改成自己的节点名</summary>
    public string WriterInstanceId { get; set; } = $"{Environment.MachineName}#{Environment.ProcessId}";
}
