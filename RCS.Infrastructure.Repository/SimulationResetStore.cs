using Dapper;
using Kean.Domain.Kernel.Repositories;
using Microsoft.Data.SqlClient;
using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository;

// 仅供本机单场地模拟库。备份表与清理在同一事务提交，保留历史审计和单调递增的写权令牌。
public sealed class SimulationResetStore(string connectionString, string simulationDatabase) : ISimulationResetStore
{
    private static readonly string[] RuntimeTables = [
        "vehicle_occupancy", "lease", "vehicle_intent", "device_task", "route_step",
        "move_request", "claim_fence", "vehicle_runtime", "route", "outbox_msg",
        "kernel_job", "kernel_operation"
    ];

    private SqlConnection OpenLocal()
    {
        var b = new SqlConnectionStringBuilder(connectionString);
        var server = b.DataSource.Split('\\')[0];
        if (string.IsNullOrWhiteSpace(simulationDatabase) || b.InitialCatalog != simulationDatabase ||
            !(server is "." or "(local)" or "localhost" or "127.0.0.1") || b.FailoverPartner.Length != 0)
            throw new ResetRejectedException("数据库与本机模拟库配置不一致。");
        return new SqlConnection(connectionString);
    }

    private const string Admin = """
        SELECT COUNT(1) FROM dbo.T_SYS_USER_ROLE ur
        JOIN dbo.T_SYS_ROLE r ON ur.ROLE_ID=r.ROLE_ID
        JOIN dbo.T_SYS_USER u ON u.USER_ID=ur.USER_ID
        WHERE ur.USER_ID=@userId AND r.ROLE_NAME=N'立库管理员'
        """;

    public async Task<bool> IsAdminAsync(int userId, CancellationToken ct)
    {
        await using var db = OpenLocal();
        return await db.ExecuteScalarAsync<int>(new CommandDefinition(Admin, new { userId }, cancellationToken: ct)) > 0;
    }

    // RMS 旧表没有 site_id，多场地环境禁止执行。保留模式仅允许尚未执行的任务重新绑定。
    private const string Check = """
        SELECT CASE
          WHEN DB_NAME() <> @simulationDatabase OR NOT EXISTS (SELECT 1 FROM dbo.site_config WHERE site_id=@site)
            OR EXISTS (SELECT 1 FROM dbo.site_config WHERE site_id<>@site)
            OR EXISTS (SELECT 1 FROM dbo.site_runtime WHERE site_id<>@site)
            OR EXISTS (SELECT 1 FROM dbo.vehicle_runtime WHERE site_id<>@site)
            THEN N'只允许重置指定的单场地模拟库。'
          WHEN NOT EXISTS (SELECT 1 FROM dbo.rms_vehicles)
            OR EXISTS (SELECT 1 FROM dbo.rms_vehicles WHERE ISNULL(rms_ip,'') NOT LIKE '127.%')
            THEN N'存在非本机模拟车辆或车辆配置为空。'
          WHEN @full=0 AND (EXISTS (SELECT 1 FROM dbo.rms_tasks WHERE ISNULL(status,-1)<>0 OR ISNULL(Rms_Id,0)<>0 OR start_time IS NOT NULL)
            OR EXISTS (SELECT 1 FROM dbo.rms_instructions)
            OR EXISTS (SELECT 1 FROM dbo.rms_tasks t JOIN dbo.kernel_job j ON j.job_id=t.job_id WHERE j.status<>'New' OR j.site_id<>@site))
            THEN N'存在已执行、已认领或未收尾的 RMS 任务，不能安全重新派发。请先对账，或确认后选择完整模拟重置。'
          ELSE N'' END
        """;

    public async Task ValidateAsync(string site, bool full, CancellationToken ct)
    {
        await using var db = OpenLocal();
        var reason = await db.ExecuteScalarAsync<string>(new CommandDefinition(Check,
            new { site, full, simulationDatabase }, cancellationToken: ct));
        if (reason != "") throw new ResetRejectedException(reason);
    }

    public async Task<string> ResetAsync(string site, bool full, int userId, CancellationToken ct)
    {
        await using var db = OpenLocal();
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var schema = $"sim_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
        var args = new { site, full, userId, simulationDatabase };
        CommandDefinition Cmd(string sql) => new(sql, args, tx, commandTimeout: 60, cancellationToken: ct);
        await db.ExecuteAsync(Cmd("""
            SET XACT_ABORT ON;
            SET LOCK_TIMEOUT 10000;
            SELECT COUNT_BIG(*) FROM dbo.site_runtime WITH (TABLOCKX,HOLDLOCK);
            SELECT COUNT_BIG(*) FROM dbo.rms_tasks WITH (TABLOCKX,HOLDLOCK);
            SELECT COUNT_BIG(*) FROM dbo.rms_instructions WITH (TABLOCKX,HOLDLOCK);
            """));
        if (await db.ExecuteScalarAsync<int>(Cmd(Admin)) == 0) throw new ResetRejectedException("管理员权限已失效。");
        var reason = await db.ExecuteScalarAsync<string>(Cmd(Check));
        if (reason != "") throw new ResetRejectedException(reason);

        // 标识符只来自程序生成的 GUID 和固定表名，业务参数均绑定传入。
        await db.ExecuteAsync(Cmd($"CREATE SCHEMA [{schema}]"));
        await db.ExecuteAsync(Cmd($"""
            SELECT @site AS site_id, @userId AS user_id, @full AS full_reset, SYSUTCDATETIME() AS at_utc INTO [{schema}].reset_info;
            SELECT * INTO [{schema}].site_runtime FROM dbo.site_runtime WHERE site_id=@site;
            SELECT * INTO [{schema}].rms_tasks FROM dbo.rms_tasks;
            SELECT * INTO [{schema}].rms_instructions FROM dbo.rms_instructions;
            """));
        foreach (var table in RuntimeTables)
        {
            await db.ExecuteAsync(Cmd($"""
                SELECT * INTO [{schema}].[{table}] FROM dbo.[{table}] WITH (TABLOCKX) WHERE site_id=@site;
                DELETE FROM dbo.[{table}] WHERE site_id=@site;
                IF EXISTS (SELECT 1 FROM dbo.[{table}] WHERE site_id=@site) THROW 51000, N'运行表清理校验失败', 1;
                """));
        }
        await db.ExecuteAsync(Cmd("""
            IF @full=1 BEGIN
                DELETE FROM dbo.rms_instructions;
                DELETE FROM dbo.rms_tasks;
            END ELSE BEGIN
                UPDATE dbo.rms_tasks SET job_id=NULL WHERE job_id IS NOT NULL;
            END;
            IF EXISTS (SELECT 1 FROM dbo.rms_tasks WHERE @full=1 OR job_id IS NOT NULL)
                OR EXISTS (SELECT 1 FROM dbo.rms_instructions) THROW 51001, N'任务清理校验失败', 1;
            UPDATE dbo.site_runtime SET paused=0, pause_reason=NULL, pause_op_id=NULL,
                run_state='Recovering', fencing_token=fencing_token+1, version=version+1,
                updated_at_utc=SYSUTCDATETIME() WHERE site_id=@site;
            """));
        await tx.CommitAsync(ct);
        return schema;
    }
}
