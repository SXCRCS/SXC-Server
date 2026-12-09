using Dapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database.Repository.Default;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：内核人工操作记录（IKernelUserOpLog，线 E-4）：写 wcs_user_op（Version_003 建表）；同一 operation_id 已存在则忽略（唯一索引 UQ_wcs_user_op_operation 兜底），
    /// shk：一次一个短事务，与调用方的工作单元无关（记录失败不回滚已执行的人工动作）【迁移方案§2.3.12 E-4】
    /// </summary>
    public sealed class KernelUserOpRepository(IServiceScopeFactory scopes, KernelOptions options) : IKernelUserOpLog
    {
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IKernelUserOpLog.AppendAsync 方法
         */
        public async Task AppendAsync(KernelUserOp op)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
            try
            {
                var ctx = db.Context;
                var now = DateTime.UtcNow;
                await ctx.Connection.ExecuteAsync(new CommandDefinition(@"IF NOT EXISTS (SELECT 1 FROM dbo.wcs_user_op WHERE site_id = @site AND operation_id = @id)
                    INSERT INTO dbo.wcs_user_op (site_id, operation_id, op_type, target_type, target_id, operator_id, reason, evidence_json, authorization_state, requested_at_utc, version, updated_at_utc)
                    VALUES (@site, @id, @type, @ttype, @tid, @op, @reason, @evidence, @state, @at, 1, @now)",
                    new
                    {
                        site = op.SiteId, id = op.OperationId, type = Cut(op.OpType, 32), ttype = Cut(op.TargetType, 16), tid = Cut(op.TargetId, 128),
                        op = Cut(op.Operator, 64), reason = Cut(op.Reason, 500), evidence = op.EvidenceJson, state = Cut(op.State, 16), at = op.RequestedUtc, now,
                    }, ctx.Transaction, _timeoutSec)).ConfigureAwait(false);
                db.Save();
            }
            catch
            {
                db.Flush();
                throw;
            }
        }

        private static string Cut(string s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
    }
}
