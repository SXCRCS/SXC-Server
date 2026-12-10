using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 内核人工操作记录持久化服务（IKernelUserOpLog）：
    /// 截断字符串长度后用构造注入的 IKernelUserOpRepository 判重写入 wcs_user_op（事务走 CommandBus）。
    /// </summary>
    public sealed class PersistentUserOpLog(IBackgroundWorkUnit<IKernelUserOpRepository> uow) : IKernelUserOpLog
    {
        public Task AppendAsync(KernelUserOp op) => uow.Execute(async repo =>
        {
            if (await repo.ExistsAsync(op.SiteId, op.OperationId).ConfigureAwait(false)) return;
            var now = DateTime.UtcNow;
            await repo.InsertAsync(new WcsUserOpModel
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
}
