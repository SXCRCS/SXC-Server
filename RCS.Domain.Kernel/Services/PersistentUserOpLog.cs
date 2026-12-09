using Microsoft.Extensions.DependencyInjection;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 内核人工操作记录持久化服务（IKernelUserOpLog）：
/// 截断字符串长度并经 Seedwork 后台工作单元（IBackgroundWorkUnit → CommandBus） 调用 IKernelUserOpRepository 判重写入 wcs_user_op。
/// </summary>
public sealed class PersistentUserOpLog(IBackgroundWorkUnit uow) : IKernelUserOpLog
{
    public Task AppendAsync(KernelUserOp op) => uow.Execute(async sp =>
    {
        var repo = sp.GetRequiredService<IKernelUserOpRepository>();
        if (await repo.ExistsAsync(op.SiteId, op.OperationId).ConfigureAwait(false)) return;
        var now = DateTime.UtcNow;
        await repo.InsertAsync(new KernelUserOpRowModel
        {
            SiteId = op.SiteId,
            OperationId = op.OperationId,
            OpType = Cut(op.OpType, 32),
            TargetType = Cut(op.TargetType, 16),
            TargetId = Cut(op.TargetId, 128),
            OperatorId = Cut(op.Operator, 64),
            Reason = Cut(op.Reason, 500),
            EvidenceJson = op.EvidenceJson,
            AuthorizationState = Cut(op.State, 16),
            RequestedAtUtc = op.RequestedUtc,
            Version = 1,
            UpdatedAtUtc = now,
        }).ConfigureAwait(false);
    });

    private static string Cut(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
