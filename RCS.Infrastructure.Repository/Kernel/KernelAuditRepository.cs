using Dapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database.Repository.Default;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Text.Json;
using static Kean.Infrastructure.Repository.Kernel.KernelStoreMapping;   // shk：Args（DateTime 按 DateTime2 传）【迁移方案§2.3.5】

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：内核审计 / 告警外发的数据库实现（IKernelAuditSink，线 B）：审计事件追加 kernel_audit，告警写 vehicle_alarm，
    /// shk：每条告警（全部级别）同时写一条 T_SYS_LOG，旧页面也能看到（2026-12-07 用户确认按 §2.3.5 原文"同时写"）。
    /// shk：内核在独立的有序发布任务上调用本类（不在单写者线程上），这里同步做 I/O；异常由内核隔离并记告警，不影响内核【迁移方案§2.3.5 / §5-C-14】
    /// shk：审计操作号 operation_id 按"场地当前写权令牌 + 审计序号"确定生成（2026-12-07 用户确认）：同一实例的同一条审计重发得到同一个号，
    /// shk：已存在（同号同种类）就不再写，幂等；换实例令牌必变，号不重复。线 E 接入人工操作时再与 kernel_operation 关联【迁移方案§2.3.5】
    /// </summary>
    public sealed class KernelAuditRepository(IServiceScopeFactory scopes, KernelOptions options) : IKernelAuditSink
    {
        private readonly string _site = options.SiteId;
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);

        /// <summary>shk：告警是否同时写 T_SYS_LOG（默认写，全部级别；契约测试关掉，避免往旧日志表留测试数据）</summary>
        public bool WriteSysLog { get; set; } = true;

        private void Tx(Action<System.Data.IDbConnection, System.Data.IDbTransaction> body)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IDefaultDb>();
            try
            {
                var ctx = db.Context;
                body(ctx.Connection, ctx.Transaction);
                db.Save();
            }
            catch
            {
                db.Flush();
                throw;
            }
        }

        /// <summary>
        /// shk：审计事件 → kernel_audit 一行：kind = 事件类型名，after_json = 事件内容（按运行期类型序列化）；
        /// shk：operation_id = AuditOperationId(场地, 当前写权令牌, 审计序号)，同号同种类已存在则跳过（幂等）【v0.4 §3.7 / 迁移方案§2.3.5】
        /// </summary>
        public void WriteAudit(KernelAuditEvent e) => Tx((cn, tx) =>
        {
            string kind = Trunc(e.GetType().Name, 32);
            long token = cn.ExecuteScalar<long?>(new CommandDefinition(
                "SELECT fencing_token FROM dbo.site_runtime WHERE site_id = @s", new { s = _site }, tx, _timeoutSec)) ?? 0;
            cn.Execute(new CommandDefinition(@"
                IF NOT EXISTS (SELECT 1 FROM dbo.kernel_audit WITH (UPDLOCK, HOLDLOCK) WHERE site_id = @s AND operation_id = @op AND kind = @kind)
                    INSERT INTO dbo.kernel_audit (audit_id, site_id, operation_id, user_op_id, actor, kind, before_json, after_json, at_utc)
                    VALUES (@id, @s, @op, NULL, 'kernel', @kind, N'{}', @after, @at)",
                Args(new   // shk：DateTime 按 DateTime2 传【迁移方案§2.3.5】
                {
                    id = Guid.NewGuid(), s = _site, op = AuditOperationId(_site, token, e.Seq), kind,
                    after = JsonSerializer.Serialize(e, e.GetType()), at = e.Utc,
                }), tx, _timeoutSec));
        });

        /// <summary>
        /// shk：审计操作号：SHA-256("audit|场地|写权令牌|审计序号") 的前 16 字节。审计序号在内核实例内单调、重启从头计，令牌随接管加一，
        /// shk：所以 (令牌, 序号) 全历史唯一；加 "audit" 前缀，与内核安全写操作号（令牌 + 操作序号直接拼）不会撞号【迁移方案§2.3.5】
        /// </summary>
        public static Guid AuditOperationId(string site, long token, long seq) =>
            new(Sha256($"audit|{site}|{token}|{seq}").AsSpan(0, 16));

        /// <summary>shk：告警 → vehicle_alarm 一行；全部级别同时写 T_SYS_LOG（LOG_MSG 取级别与类别、LOG_DATA 取说明，时间按本地时间与旧日志一致）</summary>
        public void WriteAlarm(Alarm a) => Tx((cn, tx) =>
        {
            string msg = a.Message.Length > 500 ? a.Message[..500] : a.Message;
            cn.Execute(new CommandDefinition(@"INSERT INTO dbo.vehicle_alarm (alarm_id, site_id, rms_id, level, kind, message, at_utc, version, updated_at_utc)
                VALUES (@id, @s, @rms, @level, @kind, @msg, @at, 1, @at)",
                Args(new { id = Guid.NewGuid(), s = _site, rms = a.RmsId, level = a.Level.ToString(), kind = Trunc(a.Kind.ToString(), 32), msg, at = a.UtcAt }), tx, _timeoutSec));
            if (!WriteSysLog) return;   // shk：全部级别都写 T_SYS_LOG（2026-12-07 用户确认）【迁移方案§2.3.5】
            cn.Execute(new CommandDefinition(@"INSERT INTO dbo.T_SYS_LOG (LOG_TIME, LOG_MSG, LOG_USER, LOG_IP, LOG_REQ, LOG_DATA)
                VALUES (@t, @m, NULL, NULL, @req, @data)",
                Args(new
                {
                    t = a.UtcAt.ToLocalTime(), m = Trunc($"内核{a.Level}:{a.Kind}", 50), req = Trunc($"kernel/alarm/{_site}/{a.RmsId?.ToString() ?? "-"}", 100),
                    data = a.Message,
                }), tx, _timeoutSec));
        });

        private static string Trunc(string s, int n) => s.Length > n ? s[..n] : s;
    }
}
