#nullable enable
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain;
using Kean.Domain.Shared;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Microsoft.Extensions.DependencyInjection;

namespace Kean.Infrastructure.Repository.Kernel;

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
        await repo.InsertAsync(new wcs_user_op
        {
            site_id = op.SiteId,
            operation_id = op.OperationId,
            op_type = Cut(op.OpType, 32),
            target_type = Cut(op.TargetType, 16),
            target_id = Cut(op.TargetId, 128),
            operator_id = Cut(op.Operator, 64),
            reason = Cut(op.Reason, 500),
            evidence_json = op.EvidenceJson,
            authorization_state = Cut(op.State, 16),
            requested_at_utc = op.RequestedUtc,
            version = 1,
            updated_at_utc = now,
        }).ConfigureAwait(false);
    });

    private static string Cut(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
}
