using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
// 迁移期旧系统桥接（防腐层）：只为对接旧表 / 旧作业 / 旧人工入口而存在；旧系统下线后整个 Legacy 目录删除（2026-12-09 DDD 重构集中到此）
namespace Kean.Domain.Kernel.Legacy;

/// <summary>
/// shk：投影写入器（Shadow / Active 都有）：订阅内核快照推送（SnapshotPublished）记下最新车况，独立循环每 Kernel:Projection:PeriodMs 合并一批，
/// shk：只把"按旧语义换算后有变化"的车写出（rms_vehicles、Active 再写锁格与 vehicle_occupancy，并推前端）。
/// shk：作用逻辑：旧界面 / 旧查询（V_Vehicle、WCS_CELL.runStatusRms）看得到内核车；投影是派生数据，写失败只告警、下一批整车重写，不影响内核；
/// shk：电量来自网关遥测（快照里没有），车载任务号来自网关执行器视图，充电中 = 该车有在桩充电作业【迁移方案§2.3.12 E-4】
/// </summary>
public sealed class ProjectionWriter : IAsyncDisposable
{
    private readonly string _siteId;
    private readonly SitePublication _pub;
    private readonly bool _active;
    private readonly IKernelProjectionSink _sink;
    private readonly Func<int, int> _taskNoOf;
    private readonly Func<IReadOnlySet<int>?> _chargingVehiclesOf;
    private readonly int _periodMs;
    private readonly Action<string> _warn;
    private readonly object _sync = new();
    private SiteSnapshot? _latest;
    private readonly Dictionary<int, int> _battery = new();
    private readonly Dictionary<int, string> _written = new();   // shk：已写出的签名（车号 → 换算值拼接），相同就不再写
    private readonly HashSet<int> _missingWarned = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private int _writes;
    private string? _lastError;

    private readonly Func<int, int>? _faultCodeOf;

    /// <summary>shk：构造（由 KernelSessionFactory 组装）：taskNoOf = 车载任务号、chargingVehiclesOf = 批量获取当前在桩充电车号集合（每批只取一次，避免 O(V*J) 锁复制）；
    /// faultCodeOf = 车报故障码（前端监控 error，不给为 0）</summary>
    public ProjectionWriter(string siteId, SitePublication publication, KernelMode mode, IKernelProjectionSink sink,
                            Func<int, int> taskNoOf, Func<IReadOnlySet<int>?> chargingVehiclesOf, int periodMs, Action<string>? warn = null,
                            Func<int, int>? faultCodeOf = null)
    {
        _siteId = siteId; _pub = publication; _active = mode == KernelMode.Active; _sink = sink;
        _taskNoOf = taskNoOf; _chargingVehiclesOf = chargingVehiclesOf; _periodMs = Math.Max(50, periodMs); _warn = warn ?? (_ => { });
        _faultCodeOf = faultCodeOf;
    }

    /// <summary>兼容旧签名：单车回调版本</summary>
    public ProjectionWriter(string siteId, SitePublication publication, KernelMode mode, IKernelProjectionSink sink,
                            Func<int, int> taskNoOf, Func<int, bool> chargingOf, int periodMs, Action<string>? warn = null)
        : this(siteId, publication, mode, sink, taskNoOf,
            () => null, periodMs, warn)
    {
        _legacyChargingOf = chargingOf;
    }

    private readonly Func<int, bool>? _legacyChargingOf;

    /// <summary>shk：累计写出的车次（诊断 / 验收用）</summary>
    public int Writes => Volatile.Read(ref _writes);

    /// <summary>shk：最近一次写入失败原因（成功后清空；状态查询用）</summary>
    public string? LastError { get { lock (_sync) return _lastError; } }

    /// <summary>shk：内核快照推送（订阅者线程上串行回调，只记最新快照，不做 IO）【迁移方案§2.3.12 E-4】</summary>
    public void OnSnapshot(SiteSnapshotPush push)
    {
        lock (_sync) if (_latest is null || push.Snapshot.Version >= _latest.Version) _latest = push.Snapshot;
    }

    /// <summary>shk：网关遥测（电量）【迁移方案§2.3.12 E-4】</summary>
    public void OnTelemetry(VehicleTelemetry e)
    {
        lock (_sync) _battery[e.RmsId] = (int)Math.Round(Math.Clamp(e.BatteryPercent, 0, 100));
    }

    /// <summary>shk：启动合并写循环（独立线程，PeriodicTimer）</summary>
    public void Start()
    {
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _loop = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_periodMs));
            try { while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) await FlushAsync().ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>
    /// shk：合并写一批：按最新快照换算每台车，签名变了的才写；失败把这批的签名作废（下一批重写）并告警；返回写出的车数【迁移方案§2.3.12 E-4】
    /// </summary>
    public async Task<int> FlushAsync()
    {
        SiteSnapshot? snap;
        Dictionary<int, int> battery;
        lock (_sync) { snap = _latest; battery = new Dictionary<int, int>(_battery); }
        if (snap is null) return 0;
        var chargingSet = _legacyChargingOf == null ? _chargingVehiclesOf() : null;
        var changed = new List<(VehicleProjection P, string Sig)>();
        foreach (var v in snap.Vehicles)
        {
            bool charging = _legacyChargingOf != null ? _legacyChargingOf(v.RmsId) : chargingSet?.Contains(v.RmsId) == true;
            var p = Project(v, battery.TryGetValue(v.RmsId, out var b) ? b : null, charging);
            string sig = Signature(p);
            lock (_sync) if (_written.TryGetValue(v.RmsId, out var old) && old == sig) continue;
            changed.Add((p, sig));
        }
        if (changed.Count == 0) return 0;
        try
        {
            var r = await _sink.WriteAsync(new ProjectionBatch(_siteId, _pub.BuildId, snap.Version, _active, _active, changed.Select(c => c.P).ToList())).ConfigureAwait(false);
            lock (_sync)
            {
                foreach (var (p, sig) in changed) _written[p.RmsId] = sig;
                _lastError = null;
            }
            Interlocked.Add(ref _writes, changed.Count);
            foreach (int rms in r.MissingVehicles)
                if (_missingWarned.Add(rms)) _warn($"投影：rms_vehicles 里没有车 {rms} 的行，旧界面看不到它（投影不新建行，请在 rms_vehicles 配置该车）。");
            if (r.LockConflicts > 0) _warn($"投影：有 {r.LockConflicts} 个占用格被非内核车的锁格占着，未写车号。");
            return changed.Count;
        }
        catch (Exception ex)
        {
            lock (_sync) _lastError = ex.GetBaseException().Message;
            _warn($"投影写入失败（下一批重写）：{ex.GetBaseException().Message}");
            return 0;
        }
    }

    /// <summary>
    /// shk：按旧语义换算一台车（用户 2026-12-08 确认）：rms_status 空闲 1 / 作业 2 / 故障、维护、离线 30；hand_status 维护 0 其余 1；
    /// shk：前端 state：离线 Offline、故障 / 维护 Error、在桩充电 Charging、作业 Running、其余 Idle【迁移方案§2.3.12 E-4】
    /// </summary>
    public VehicleProjection Project(VehicleView v, int? battery) =>
        Project(v, battery, _legacyChargingOf != null ? _legacyChargingOf(v.RmsId) : _chargingVehiclesOf()?.Contains(v.RmsId) == true);

    public VehicleProjection Project(VehicleView v, int? battery, bool charging)
    {
        var map = _pub.Map;
        bool down = !v.Online || v.State is VehicleState.Fault or VehicleState.Maintenance or VehicleState.Offline;
        int status = down ? 30 : v.State == VehicleState.Working ? 2 : 1;
        string front = !v.Online || v.State == VehicleState.Offline ? "Offline"
            : v.State is VehicleState.Fault or VehicleState.Maintenance ? "Error"
            : charging ? "Charging"
            : v.State == VehicleState.Working ? "Running" : "Idle";
        var cells = v.OccupiedCells.Distinct().OrderBy(c => c).ToList();
        return new VehicleProjection(
            v.RmsId, _pub.Codes.CodeOf(v.LastConfirmed.CellIdx), v.LastConfirmed.Layer, battery, charging, status, _taskNoOf(v.RmsId),
            v.State == VehicleState.Maintenance ? 0 : 1, v.Load == LoadState.Loaded, front,
            cells.Select(c => (map.LayerOf(c), map.LocalOf(c))).ToList(),
            cells.Select(c => _pub.Codes.CodeOf(c)).Where(c => c != null).Select(c => c!).ToList(),
            v.RouteId ?? "pose",
            _faultCodeOf?.Invoke(v.RmsId) ?? 0);
    }

    private static string Signature(VehicleProjection p) =>
        string.Join("|", p.CellCode, p.Layer, p.Battery, p.Charging, p.RmsStatus, p.TaskNo, p.HandStatus, p.Loaded, p.FrontState, p.SourceRef, p.FaultCode, string.Join(",", p.OccupiedCodes),
            string.Join(",", p.Occupied.Select(o => $"{o.Layer}:{o.Local}")));

    /// <summary>shk：停循环（会话关停时调用；不再写，旧表保留最后一次投影）</summary>
    public async ValueTask DisposeAsync()
    {
        if (_cts is null) return;
        _cts.Cancel();
        try { if (_loop != null) await _loop.ConfigureAwait(false); } catch { }
        _cts.Dispose();
        _cts = null;
    }
}
