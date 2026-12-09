// 迁移期旧系统桥接（防腐层）：只为对接旧表 / 旧作业 / 旧人工入口而存在；旧系统下线后整个 Legacy 目录删除（2026-12-09 DDD 重构集中到此）
using Kean.Domain.Shared;

namespace Kean.Domain.Kernel.Legacy
{
    /// <summary>
    /// shk：旧调度作业门控实现：只有内核以 Active 挂载时才跳过（Off / Shadow / 启动失败未挂载都不跳，旧系统照常）；
    /// shk：跳过名单默认为面向车的 10 个作业，保留输送线 / WMS 链路（InstructionGenerate、InstructionSend、InstructionComplete、AutoGetManageTask 等）【迁移方案§2.3.12 E-3 / §3.5】
    /// </summary>
    public sealed class LegacyJobGate(KernelHost host, KernelOptions options) : ILegacyJobGate
    {
        /// <summary>shk：内置默认跳过名单（作业类名）</summary>
        public static readonly IReadOnlyList<string> DefaultSkipWhenActive = new[]
        {
            "RmsTaskScheduleJob", "RmsInstructionsScheduleJob", "AutoDealSelectRmsTaskJob", "RmsUpToGetGoodsTaskJob",
            "AutoFinishInstructionTaskJob", "AutoFinishRmsTaskJob", "AutoCheckDeathLockJob", "AutoCheckOtherRouteTaskJob",
            "AutoChangeLayerTaskJob", "AutoBatteyTaskJob",
        };

        private readonly HashSet<string> _skip = new(
            options.LegacyJobs?.SkipWhenActive is { Count: > 0 } list ? list : DefaultSkipWhenActive, StringComparer.OrdinalIgnoreCase);

        /*
         * 实现 Kean.Domain.Shared.ILegacyJobGate.Skip 方法
         */
        public bool Skip(string jobName) => host.IsActive && _skip.Contains(jobName);
    }
}
