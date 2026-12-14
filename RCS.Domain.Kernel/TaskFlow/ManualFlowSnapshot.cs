namespace Kean.Domain.Kernel.TaskFlow;

public interface IManualFlowSnapshot
{
    Task<FlowPage> ReadAsync(string site, int limit, CancellationToken stop);
}

// 使用当前内核已持有的会话，查询不能建立连接、激活内核或恢复请求。
public sealed class ManualFlowSnapshot(KernelHost host, KernelOptions options) : IManualFlowSnapshot
{
    public async Task<FlowPage> ReadAsync(string site, int limit, CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if (site != options.SiteId || limit is < 1 or > 100)
            throw new InvalidOperationException("无效站点或查询范围");
        var session = host.Session;
        if (session == null) return new("Off", DateTime.UtcNow, []);
        var frame = await session.Runtime.ReadManualSnapshotAsync(stop)
            .WaitAsync(TimeSpan.FromSeconds(3), stop).ConfigureAwait(false);
        var items = ManualProjection.Project(frame, session.Publication.Codes);
        if (!ReferenceEquals(session, host.Session)) throw new InvalidOperationException("内核会话已切换");
        return new(session.Mode.ToString(), DateTime.UtcNow, items);
    }
}
