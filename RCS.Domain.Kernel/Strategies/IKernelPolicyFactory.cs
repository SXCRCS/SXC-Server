using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
using Kean.Domain.Kernel.Strategies.Dispatch;

namespace Kean.Domain.Kernel.Strategies;

/// <summary>
/// 调度与充电策略工厂契约：避免在内核启动组装里硬编码具体策略类，方便按现场通过 DI 替换派车 / 充电算法。
/// </summary>
public interface IKernelPolicyFactory
{
    IDispatchPolicy CreateDispatchPolicy(StrategyConfig config);
    IChargingPolicy CreateChargingPolicy(StrategyConfig config);
}

/// <summary>
/// 默认策略工厂：严格顺序派车 + 默认充电策略。
/// </summary>
public sealed class DefaultKernelPolicyFactory : IKernelPolicyFactory
{
    public IDispatchPolicy CreateDispatchPolicy(StrategyConfig config) => new StrictOrderDispatchPolicy(config);
    public IChargingPolicy CreateChargingPolicy(StrategyConfig config) => new DefaultChargingPolicy(config);
}
