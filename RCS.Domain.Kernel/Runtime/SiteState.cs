using Kean.Domain.Kernel.Enums;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 场地级共享可变状态（只在循环线程上读写，单写者，不加锁）：各领域服务与 SiteRuntime 持有同一个实例。
/// </summary>
internal sealed class SiteState
{
    /// <summary>场地运行状态（Running / Recovering / Paused）</summary>
    public SiteRunState RunState = SiteRunState.Running;

    /// <summary>场地变化版本号：车推进、路线结束、状态迁移、人工处置时加一；排队的移动请求只在它变化后才重试（事件唤醒，不空转）</summary>
    public long ChangeVersion;
}
