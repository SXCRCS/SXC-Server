using Kean.Application.Query.Interfaces;
using Kean.Domain.Kernel.TaskFlow;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

public sealed class KernelFlowQuery(IManualFlowSnapshot live, IFlowHistory history) : IKernelFlowQuery
{
    public async Task<FlowPage> GetAsync(string site, int limit, CancellationToken stop)
    {
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        var recent = await history.ReadAsync(site, limit, stop).ConfigureAwait(false);
        var page = await live.ReadAsync(site, limit, stop).ConfigureAwait(false);
        var combined = page.Items.Concat(recent.Select(HistoryProjection.Project))
            .OrderByDescending(f => f.Scope == "Live" && f.Steps.Last().State == "Pending")
            .ThenByDescending(f => f.UpdatedAtUtc).ThenBy(f => f.FlowId, StringComparer.Ordinal)
            .Take(limit).ToArray();
        return page with { Items = combined };
    }
}
