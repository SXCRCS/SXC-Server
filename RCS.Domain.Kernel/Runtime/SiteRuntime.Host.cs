using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Host.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
// 2026-12-09 DDD 重构：通道 / 发布任务、写权令牌、限时等待三块基础设施机制分别抽到 HostOutbox / WriterFence / BoundedWait，
// 本文件只保留 SiteRuntime 内部调用的同名薄封装（其他 partial 的调用点不变），逻辑不变。
namespace Kean.Domain.Kernel.Runtime;

// shk：生产宿主接入用的内核机制（迁移方案 §2.2 / §5）：
// shk：① 有序外发通道——许可推送（宿主异步模式下）、审计事件、告警按产生顺序由独立发布任务回调宿主【§5-C-7 / C-14】（见 HostOutbox）；
// shk：② 设备端口与落库的限时等待——超时按"结果未知 / 写失败"走内核既有的冻结与对账出口【§5-C-1 / C-2】（见 BoundedWait）；
// shk：③ 写权与操作回执【v0.4 §1.3 / §3.7】（见 WriterFence）。
public sealed partial class SiteRuntime {

    // shk：有序外发通道（构造函数第一步创建：Raise → EmitAlarm 依赖它）
    private readonly HostOutbox _host;
    // shk：快照版本号（BuildSnapshot 原子加一）【§5-C-8】
    private long _snapshotVersion;
    // shk：写权令牌、操作序号、fail-closed 标志
    private readonly WriterFence _fence = new();

    /// <summary>shk：外发通道的故障上报：投递进收件箱记 Warning 告警（不在发布线程改内核状态）</summary>
    private void ReportHostFault(object payload, int? rmsId, string message, string name) =>
        Post(payload, () => { Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, rmsId, message); return Task.CompletedTask; }, name);

    /// <summary>shk：构造末尾由 StartLoop 调用：需要时启动有序外发任务（与快照发布任务相互独立）</summary>
    private void StartHostPublisher() => _host.Start(_cfg.HostedAsyncMode);

    /// <summary>
    /// shk：宿主异步模式下，把本条消息产生的许可推送按循环处理顺序写进外发通道，由发布任务统一发布；
    /// shk：返回 true 表示已接管（调用方不再在等待方线程发布）。同步模式返回 false，保持 demo 的"调用方线程发布"语义【§5-C-7】
    /// </summary>
    private bool RoutePushesToHost(List<PermitPush>? pushes) {
        if (!_cfg.HostedAsyncMode) return false;
        _host.EnqueuePushes(pushes);
        return true;
    }

    // 2026-12-10 解环第 2 步：限时等待（TryDevice / WaitDevice / WaitStore）、写权（AcquireWriter / NewOp / EnterFenced）移到 KernelIo

    /// <summary>shk：写权实例标识（写进 site_runtime.writer_instance_id，只用于审计 / 交接告警）；宿主可在 Recover 前改成自己的节点名</summary>
    public string WriterInstanceId { get; set; } = $"{Environment.MachineName}#{Environment.ProcessId}";

    /// <summary>shk：当前持有的写权令牌（诊断 / 宿主日志用）</summary>
    public long WriterToken => _fence.Token;
}
