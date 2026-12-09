using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 内核审计与告警持久化服务（IKernelAuditSink）：
/// 将审计事件写入 kernel_audit（幂等 operation_id），告警写入 vehicle_alarm 并按 WriteSysLog 同步写 T_SYS_LOG。
/// </summary>
public sealed class PersistentKernelAuditSink(KernelUnitOfWorkExecutor uow, KernelOptions options) : IKernelAuditSink
{
    private readonly string _site = options.SiteId;

    /// <summary>告警是否同时写 T_SYS_LOG（默认写，全部级别）</summary>
    public bool WriteSysLog { get; set; } = true;

    public void WriteAudit(KernelAuditEvent e) => uow.ExecuteSync(async sp =>
    {
        var repo = sp.GetRequiredService<IKernelAuditRepository>();
        string kind = Trunc(e.GetType().Name, 32);
        long token = await repo.GetFencingTokenAsync(_site).ConfigureAwait(false);
        var opId = AuditOperationId(_site, token, e.Seq);
        if (await repo.AuditExistsForUpdateAsync(_site, opId, kind).ConfigureAwait(false)) return;
        await repo.InsertAuditAsync(new KernelAuditRowModel
        {
            AuditId = Guid.NewGuid(),
            SiteId = _site,
            OperationId = opId,
            UserOpId = null,
            Actor = "kernel",
            Kind = kind,
            BeforeJson = "{}",
            AfterJson = JsonSerializer.Serialize(e, e.GetType()),
            AtUtc = e.Utc,
        }).ConfigureAwait(false);
    });

    /// <summary>审计操作号：SHA-256("audit|场地|写权令牌|审计序号") 的前 16 字节</summary>
    public static Guid AuditOperationId(string site, long token, long seq) =>
        new(Sha256($"audit|{site}|{token}|{seq}").AsSpan(0, 16));

    public void WriteAlarm(Alarm a) => uow.ExecuteSync(async sp =>
    {
        var repo = sp.GetRequiredService<IKernelAuditRepository>();
        string msg = a.Message.Length > 500 ? a.Message[..500] : a.Message;
        await repo.InsertAlarmAsync(new VehicleAlarmRowModel
        {
            AlarmId = Guid.NewGuid(),
            SiteId = _site,
            RmsId = a.RmsId,
            Level = a.Level.ToString(),
            Kind = Trunc(a.Kind.ToString(), 32),
            Message = msg,
            AtUtc = a.UtcAt,
            Version = 1,
            UpdatedAtUtc = a.UtcAt,
        }).ConfigureAwait(false);

        if (!WriteSysLog) return;
        var localNow = DateTime.Now;
        await repo.InsertSysLogAsync(new KernelSysLogRowModel
        {
            LogTime = a.UtcAt.ToLocalTime(),
            LogMsg = Trunc($"内核{a.Level}:{a.Kind}", 50),
            LogUser = null,
            LogIp = null,
            LogReq = Trunc($"kernel/alarm/{_site}/{a.RmsId?.ToString() ?? "-"}", 100),
            LogData = a.Message,
            CreateTime = localNow,
            UpdateTime = localNow,
        }).ConfigureAwait(false);
    });

    private static string Trunc(string s, int n) => s.Length > n ? s[..n] : s;
}
