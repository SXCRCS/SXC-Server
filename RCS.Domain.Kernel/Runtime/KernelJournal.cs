using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 内核日志：告警与结构化审计事件的内存环形缓冲（各最近 1000 条）+ 审计单调序号，并按产生顺序交给有序外发通道。
/// 只在循环线程上调用（单写者）。最底层组件：只依赖时钟、拍号与 HostOutbox，不回调任何领域服务。
/// 2026-12-10 DDD 重构（SiteRuntime 解环第 1 步）自 SiteRuntime.Raise 与 SiteRuntime.Occupancy.Audit 抽出，逻辑不变。
/// </summary>
internal sealed class KernelJournal
{
    private readonly IClock _clock;
    private readonly Func<int> _now;
    private readonly HostOutbox _host;
    private readonly List<Alarm> _alarms = new();
    // yzc: 【章节8.4-Shk-执行期占用】审计事件环形缓冲（最近 1000 条）与单调序号
    private readonly List<KernelAuditEvent> _audit = new();
    private long _auditSeq;
    // 已确认没有未复位告警的对象（车号，或场地告警种类）。重启后为空：第一次恢复正常时照样复位一次，上次运行留下的告警也能收口
    private readonly HashSet<(int? RmsId, AlarmKind? Kind)> _cleared = new();

    // 只读车表（循环线程上读）：车辆告警据此补位置上下文（层、最后确认格、当前路线）
    private readonly IReadOnlyDictionary<int, VehicleRuntime>? _vehicles;

    public KernelJournal(IClock clock, Func<int> now, HostOutbox host, IReadOnlyDictionary<int, VehicleRuntime>? vehicles = null)
    {
        _clock = clock;
        _now = now;
        _host = host;
        _vehicles = vehicles;
    }

    /// <summary>当前告警缓冲（快照构造时 ToList 拷贝）</summary>
    public IReadOnlyList<Alarm> Alarms => _alarms;

    /// <summary>当前审计事件缓冲（快照构造时 ToList 拷贝）</summary>
    public IReadOnlyList<KernelAuditEvent> AuditEvents => _audit;

    /// <summary>
    /// 产生一条告警。code 不给时按种类取默认稳定标识（KernelAlarmCodes.Of）；车辆告警自动补位置上下文（层 / 最后确认格 / 当前路线），
    /// args 里补 rmsId，便于前端按 Code + Args 渲染多语言文案（Message 保留中文兜底）
    /// </summary>
    public void Raise(AlarmLevel level, AlarmKind kind, int? rmsId, string msg, string? code = null, IReadOnlyDictionary<string, object?>? args = null) {
        int? layer = null, cell = null;
        string? routeId = null;
        TravelAxis? axis = null;
        if (rmsId is int r && _vehicles != null && _vehicles.TryGetValue(r, out var v)) {
            if (v.LastConfirmed is { } p) { layer = p.Layer; cell = p.CellIdx; axis = p.Axis; }
            routeId = v.Route?.RouteId;
        }
        if (rmsId is int id && (args == null || !args.ContainsKey("rmsId"))) {
            var d = args == null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(args);
            d["rmsId"] = id;
            args = d;
        }
        var a = new Alarm(_clock.UtcNow, level, kind, rmsId, msg, code ?? KernelAlarmCodes.Of(kind), args, layer, cell, routeId, axis);
        _alarms.Add(a);
        if (_alarms.Count > 1000) _alarms.RemoveRange(0, _alarms.Count - 1000);
        if (level is AlarmLevel.Warning or AlarmLevel.Critical) _cleared.Remove(rmsId != null ? (rmsId, null) : (null, kind));
        _host.EmitAlarm(a);   // shk：同时交给审计外发通道（接了 IKernelAuditSink 才有效），内存缓冲被覆盖也不丢【迁移方案§5-C-14】
    }

    /// <summary>车恢复正常（转可调度且在线，或正常走完一条路线）：该车还没复位的告警都记复位时间</summary>
    public void ClearVehicle(VehicleRuntime v) {
        if (v.Life == VehicleLife.Schedulable && v.Online && _cleared.Add((v.RmsId, null))) _host.EmitAlarmClear(v.RmsId, null, _clock.UtcNow);
    }

    /// <summary>场地告警的原因已消除（等待环解开、占用校验恢复）</summary>
    public void ClearSite(AlarmKind kind) {
        if (_cleared.Add((null, kind))) _host.EmitAlarmClear(null, kind, _clock.UtcNow);
    }

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】追加一条审计事件（门锁内调用）</summary>
    public void Audit(Func<long, int, DateTime, KernelAuditEvent> make) {
        var e = make(++_auditSeq, _now(), _clock.UtcNow);
        _audit.Add(e);
        if (_audit.Count > 1000) _audit.RemoveRange(0, _audit.Count - 1000);
        _host.EmitAudit(e);   // shk：同时交给审计外发通道（接了 IKernelAuditSink 才有效），按产生顺序落库，环形缓冲覆盖也不丢【迁移方案§5-C-14】
    }

    /// <summary>场地重置：清告警缓冲（审计序号不清零，与原 ResetAll 一致）</summary>
    public void ClearAlarms() => _alarms.Clear();

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】审计事件随场地重置清空（序号不清零）</summary>
    public void ClearAudit() => _audit.Clear();
}
