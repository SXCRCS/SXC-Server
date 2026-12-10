using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 场地级共享可变状态（只在循环线程上读写，单写者，不加锁）：各领域服务与 SiteRuntime 持有同一个实例。
/// 用公开字段而非属性：保持原字段的 ++ / 赋值语义不变。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 3 步）自 SiteRuntime._runState / _changeVersion 收拢，逻辑不变。
/// </summary>
internal sealed class SiteState
{
    /// <summary>场地运行状态（Running / Recovering / Paused）</summary>
    public SiteRunState RunState = SiteRunState.Running;

    /// <summary>yzc: 场地变化版本号：车推进、路线结束、状态迁移、人工处置时加一；排队的移动请求只在它变化后才重试（事件唤醒，不空转）</summary>
    public long ChangeVersion;
}
