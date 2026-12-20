using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
// 迁移期旧系统桥接（防腐层）：只为对接旧表 / 旧作业 / 旧人工入口而存在；旧系统下线后整个 Legacy 目录删除（2026-12-09 DDD 重构集中到此）
using Kean.Domain.Kernel.Vehicles;

namespace Kean.Domain.Kernel.Legacy;

/// <summary>
/// shk：业务桥接（Active）：rms_tasks ⇄ 内核作业库。旧链路 IO_CONTROL → T_DEVICE_TASK → rms_tasks（InstructionGenerate / InstructionSend / AutoGetManageTask）照跑，
/// shk：桥接接替 Active 下被门控跳过的旧作业的业务部分（选车、推进、取放确认、完成回写、取消 / 改车），角色等同 demo 的 DemoBusinessDriver。
/// shk：① 入池：status = 0、job_id 空、task_kind ∈ {0,1,2,3} → 格码换全局格 → JobRecord（作业号 RMS-{Task_no}，优先级 = task_level，下单时间 = create_time）→ 作业库 Add → 条件回写 job_id；
/// shk：   作业号由 Task_no 决定，Add 成功、回写失败的下一轮直接补回写（幂等，重启不重复入池；补上之前作业可能已派出，按“业务行还在”处理，不作废、不写进度）。task_kind 5 / 97～100 不进内核（E-Q6）、指定车任务不入池（用户确认），只告警。
/// shk：② 进度回写（按作业状态推出、不一致才写）：认领 → 1 + 车号；段 1 到起点 → 2；取货确认后 → 3；段 2 到终点 → 4；回池 → 0、清车号。
/// shk：③ 取放：段完成后经网关原地服务顶升 / 放下（用户确认：网关加原地服务入口，内核不改），车已是目标载货状态（重启后）就不再下发；
/// shk：   取货 → 起点货位回写 → status 3 → ConfirmPickup（提交段 2），顶升后车上没货（空顶）则放下托板、转待人工，不改货位；放货 → 终点货位 + 条码 + IO_CONTROL = 12 → 收尾（T_DEVICE_TASK 推进、UpdateVehicle、删行，E-Q7）→ ConfirmDropoff。
/// shk：   先业务回写、后确认作业：崩在中间重启后作业仍在，按"车已放下 + 行已删"补确认，不重复回写 WMS。
/// shk：④ 取消 / 改车：900 → CancelJob（作废后删行，同旧 DealTaskWithStatus_Cancel）；600 → CancelJob(改车)，回池后写回 0；行被删 = 取消；载货中拒绝并转人工（用户确认）。
/// shk：⑤ 充电作业：段到桩（请求完成）→ ConfirmChargingStarted；结束由充电策略按电量判（EndCharging），桥接不管。
/// shk：作用逻辑：独立循环（Kernel:Bridge:TickMs），不在内核 Pump 线程上，业务库读写不拖慢内核；所有写入可重复执行，失败只告警、下一轮重试【迁移方案§2.3.12 E-3】
/// </summary>
public sealed class BusinessBridge
{
    /// <summary>shk：业务作业号前缀（内核作业号 = 前缀 + rms_tasks.Task_no）</summary>
    public const string JobPrefix = "RMS-";

    private readonly SiteMap _map;
    private readonly CellCodeIndex _codes;
    private readonly IBusinessTaskPort _repo;
    private readonly IJobStore _jobs;
    private readonly DispatchCoordinator _coordinator;
    private readonly IMoveGateway _moves;
    private readonly Func<int, MoveKind, Task<VehicleServiceResult>> _service;
    private readonly Func<Task<IReadOnlyList<VehicleView>>> _vehicles;
    private readonly Func<int> _nowTick;
    private readonly Func<DateTime> _utcNow;
    private readonly BridgeOptions _opt;
    private readonly Action<string> _info;
    private readonly Action<string> _warn;

    private Dictionary<long, BusinessTask> _rows = new();
    private Dictionary<string, BusinessTask> _byJob = new(StringComparer.Ordinal);
    private bool _scanned;
    private DateTime _lastScan = DateTime.MinValue;
    private int _running;
    private readonly Dictionary<string, (MoveKind Kind, Task<VehicleServiceResult> Task)> _svc = new(StringComparer.Ordinal);   // shk：在途原地服务（作业号#段 → 动作 + 结果；按段区分，取货的结果不会被当成放货）
    private readonly Dictionary<string, DateTime> _retryAt = new(StringComparer.Ordinal);                                        // shk：原地服务失败后的重试时刻（作业号#段）
    private readonly HashSet<string> _serviceDone = new(StringComparer.Ordinal);    // shk：本进程内已成功的原地服务（作业号#段），防止回写失败重试时重复顶升 / 放下
    private readonly HashSet<long> _started = new();                              // 【TCP车辆链路补齐方案 §6】已回告“任务开始”的业务任务号（本进程去重；跨重启由仓储 start_time 条件写入去重）
    private readonly HashSet<string> _emptyLift = new(StringComparer.Ordinal);      // 顶升后没有货的作业：先放下托板再转待人工
    private readonly Dictionary<string, string> _failed = new(StringComparer.Ordinal);   // 已写给 WMS 的待人工原因（作业号 → 原因），变了才再写
    private readonly HashSet<string> _dropWritten = new(StringComparer.Ordinal);    // shk：放货回写（货位 / IO_CONTROL）已成功的作业，收尾失败重试时不再重复通知 WMS
    private readonly Dictionary<string, DateTime> _warned = new(StringComparer.Ordinal);
    private readonly List<string> _events = new();
    private readonly Func<int, bool, Task>? _onGoodsChanged;

    /// <summary>shk：构造：依赖都由 StartKernel 的 Active 组装传入（网关原地服务、内核快照、执行器、作业库、移动网关）【迁移方案§2.3.12 E-3】</summary>
    public BusinessBridge(SiteMap map, CellCodeIndex codes, IBusinessTaskPort repo, IJobStore jobs, DispatchCoordinator coordinator, IMoveGateway moves,
                          Func<int, MoveKind, Task<VehicleServiceResult>> service, Func<Task<IReadOnlyList<VehicleView>>> vehicles,
                          Func<int> nowTick, Func<DateTime> utcNow, BridgeOptions options, Action<string>? info = null, Action<string>? warn = null,
                          Func<int, bool, Task>? onGoodsChanged = null)
    {
        _map = map; _codes = codes; _repo = repo; _jobs = jobs; _coordinator = coordinator; _moves = moves;
        _service = service; _vehicles = vehicles; _nowTick = nowTick; _utcNow = utcNow; _opt = options;
        _info = info ?? (_ => { });
        _warn = warn ?? (_ => { });
        _onGoodsChanged = onGoodsChanged;
    }

    /// <summary>shk：作业号 ↔ Task_no</summary>
    public static string JobIdOf(long taskNo) => JobPrefix + taskNo;

    /// <summary>shk：最近的桥接事件（诊断 / 验收用，最多保留 2000 条）</summary>
    public IReadOnlyList<string> Events { get { lock (_events) return _events.ToList(); } }

    /// <summary>
    /// shk：桥接一拍（由宿主的桥接循环调用；上一拍没结束则本拍跳过，不重入）：到扫描间隔先整表扫描（入池 / 取消 / 改车 / 孤儿行），再跟进作业进度与原地取放【迁移方案§2.3.12 E-3】
    /// </summary>
    public async Task TickAsync()
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        try
        {
            var utc = _utcNow();
            bool scanned = false;
            if (!_scanned || (utc - _lastScan).TotalMilliseconds >= _opt.ScanMs)
            {
                await ScanAsync().ConfigureAwait(false);
                _lastScan = utc;
                _scanned = true;
                scanned = true;
            }
            await ProgressAsync(scanned).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Warn("tick", $"业务桥接本拍异常：{ex.GetBaseException().Message}");
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    // ============================== 扫描：入池 / 取消 / 改车 ==============================

    /// <summary>shk：整表扫描 rms_tasks：未入池的按规则收集后单事务批量绑定；已入池的处理 900 / 600 与作业库对不上的情况【迁移方案§2.3.12 E-3】</summary>
    private async Task ScanAsync()
    {
        var rows = await _repo.ScanAsync().ConfigureAwait(false);
        _rows = rows.GroupBy(r => r.TaskNo).ToDictionary(g => g.Key, g => g.First());
        _byJob = _rows.Values.Where(r => r.JobId != null).GroupBy(r => r.JobId!).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var pendingBind = new List<(BusinessTask Row, string JobId)>();
        foreach (var r in _rows.Values.ToList())
        {
            try
            {
                if (r.JobId is null)
                {
                    if (await PrepareIntakeAsync(r).ConfigureAwait(false) is { } jobId) pendingBind.Add((r, jobId));
                }
                else
                {
                    await BoundRowAsync(r).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Warn($"row:{r.TaskNo}", $"rms_tasks {r.TaskNo} 处理失败（下一轮重试）：{ex.GetBaseException().Message}");
            }
        }

        if (pendingBind.Count > 0)
        {
            try
            {
                var boundNos = await _repo.BindJobsBatchAsync(pendingBind.Select(x => (x.Row.TaskNo, x.JobId)).ToList()).ConfigureAwait(false);
                foreach (var (r, jobId) in pendingBind)
                {
                    if (!boundNos.Contains(r.TaskNo))
                    {
                        // 没写上：行刚被删，或这次没更新到。不在这里下结论，下一轮整表扫描再定（行还在就补绑，行没了按已删除作废）
                        Warn($"bind:{r.TaskNo}", $"rms_tasks {r.TaskNo} 的 job_id 没有写上（作业 {jobId} 已建），下一轮扫描后重试");
                        continue;
                    }
                    var bound = r with { JobId = jobId };
                    _rows[r.TaskNo] = bound;
                    _byJob[jobId] = bound;
                    Event($"入池 {jobId}：{r.StartCell} → {r.EndCell}，优先级 {r.Level}");
                }
            }
            catch (Exception ex)
            {
                Warn("batch-bind", $"rms_tasks 批量入池回写失败（{pendingBind.Count} 条，下一轮重试）：{ex.GetBaseException().Message}");
            }
        }
    }

    /// <summary>校验未入池行并在作业库建作业，返回待批量回写 rms_tasks.job_id 的作业号（不合格返回 null）；作业已建、上次没绑上的直接补绑</summary>
    private async Task<string?> PrepareIntakeAsync(BusinessTask r)
    {
        string jobId = JobIdOf(r.TaskNo);
        // 作业已建但 job_id 没写上：不再看业务状态，先补绑（期间作业可能已派出，业务也可能已取消 / 改车，绑上后按已入池的行处理）
        if (_jobs.Get(jobId) is { Status: not (JobStatus.Completed or JobStatus.Cancelled) }) return jobId;
        if (r.Status == 900)   // 还没入池就取消：没有作业要收，直接删行
        {
            await _repo.CancelledAsync(r).ConfigureAwait(false);
            Forget(r);
            Event($"取消 rms_tasks {r.TaskNo}：还没入池，业务行已删除");
            return null;
        }
        if (r.TaskKind is not (0 or 1 or 2 or 3))
        {
            if (r.Status < 600)
                Warn($"kind:{r.TaskNo}", $"rms_tasks {r.TaskNo} task_kind = {r.TaskKind}（换层 / 充电 / 避让）Active 下不进内核，已忽略；内核自己决定换层、充电、避让（E-Q6）");
            return null;
        }
        if (r.Status != 0)
        {
            if (r.Status == 1 && r.RmsId != 0)
                Warn($"fixed:{r.TaskNo}", $"rms_tasks {r.TaskNo} 是指定车任务（车 {r.RmsId}），Active 下不入内核，请人工处理或改为普通任务");
            else if (r.Status < 600)
                Warn($"legacy:{r.TaskNo}", $"rms_tasks {r.TaskNo} 状态 {r.Status} 且未入内核（Active 前旧调度已开始的任务），内核不接管，请人工处理");
            return null;
        }
        if (!_codes.TryGetCell(r.StartCell ?? "", out int from) || !_codes.TryGetCell(r.EndCell ?? "", out int to))
        {
            Warn($"cell:{r.TaskNo}", $"rms_tasks {r.TaskNo} 起点 {r.StartCell} 或终点 {r.EndCell} 不在已发布地图上，不入内核");
            return null;
        }
        if (_jobs.Get(jobId) is null) await _jobs.AddAsync(NewJob(jobId, r, from, to)).ConfigureAwait(false);
        return jobId;
    }

    /// <summary>shk：由业务行建内核作业（下单时间按本地时间转 UTC；段 1 未载货可安全中止，允许死锁级 3 自动撤销回池）【迁移方案§2.3.12 E-3】</summary>
    private JobRecord NewJob(string jobId, BusinessTask r, int from, int to) => new()
    {
        JobId = jobId,
        Kind = IntentKind.Transport,
        Pickup = new PoseGoal(_map.LayerOf(from), from),
        Dropoff = new PoseGoal(_map.LayerOf(to), to),
        Priority = r.Level,
        OrderTimeUtc = r.CreateTime is DateTime ct
            ? (ct.Kind == DateTimeKind.Utc ? ct : DateTime.SpecifyKind(ct, DateTimeKind.Local).ToUniversalTime())
            : _utcNow(),
        Abortable = true,
    };

    /// <summary>shk：已入池的业务行：处理取消（900）/ 改车（600），以及作业库里查不到或已作废的作业【迁移方案§2.3.12 E-3】</summary>
    private async Task BoundRowAsync(BusinessTask r)
    {
        var j = _jobs.Get(r.JobId!);
        int now = _nowTick();
        if (r.Status == 900 || j?.Status == JobStatus.Cancelled)
        {
            var res = j is null || j.Status == JobStatus.Cancelled ? null : await _coordinator.CancelJobAsync(r.JobId!, now, false, $"业务取消（rms_tasks {r.TaskNo} status = 900）").ConfigureAwait(false);
            j = _jobs.Get(r.JobId!);
            if (j is null || j.Status == JobStatus.Cancelled)
            {
                await _repo.CancelledAsync(r).ConfigureAwait(false);
                Forget(r);
                Event($"取消 {r.JobId}：作业已作废，业务行已删除");
            }
            else if (res is { State: CancelJobState.Rejected })
                Warn($"cancel:{r.TaskNo}", $"rms_tasks {r.TaskNo} 取消被拒：{res.Reason}");
            return;
        }
        if (j is null)
        {
            // shk：作业库里没有（如作业行被清）：待选车的重新入池（同号作业已结束的整行覆盖），其余只告警
            if (r.Status == 0 && _codes.TryGetCell(r.StartCell ?? "", out int from) && _codes.TryGetCell(r.EndCell ?? "", out int to))
            {
                await _jobs.AddAsync(NewJob(r.JobId!, r, from, to)).ConfigureAwait(false);
                Event($"重新入池 {r.JobId}（作业库里没有该作业）");
            }
            else Warn($"nojob:{r.TaskNo}", $"rms_tasks {r.TaskNo} 已关联作业 {r.JobId}，但作业库里没有该作业（status {r.Status}），请人工处理");
            return;
        }
        // 还没派出时业务改了优先级：按新的排队（已派出的不变）
        if (j.Status == JobStatus.New && j.Priority != r.Level
            && await _jobs.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.New, JobStatus.New, now, x => x.Priority = r.Level).ConfigureAwait(false))
            Event($"改优先级 {j.JobId}：{j.Priority} → {r.Level}");
        if (r.Status == 600)
        {
            var res = await _coordinator.CancelJobAsync(r.JobId!, now, true, $"业务改车（rms_tasks {r.TaskNo} status = 600）").ConfigureAwait(false);
            if (res.State == CancelJobState.Rejected) Warn($"reassign:{r.TaskNo}", $"rms_tasks {r.TaskNo} 改车被拒：{res.Reason}");
            if (_jobs.Get(r.JobId!)?.Status == JobStatus.New)
            {
                await _repo.UpdateProgressAsync(r.TaskNo, 0, 0).ConfigureAwait(false);
                Remember(r with { Status = 0, RmsId = 0 });
                Event($"改车 {r.JobId}：已关闭认领回池，重新选车");
            }
        }
    }

    // ============================== 进度：回写 / 原地取放 / 确认 ==============================

    /// <summary>shk：跟进全部活动作业：先收集全部变化进度单事务批量回写，再执行首次开始回告与段完成后取放；充电作业到桩确认；业务行已删的作业按孤儿处理【迁移方案§2.3.12 E-3】</summary>
    private async Task ProgressAsync(bool scanned)
    {
        IReadOnlyList<VehicleView>? vs = null;
        async Task<VehicleView?> VehicleAsync(int rms) => (vs ??= await _vehicles().ConfigureAwait(false)).FirstOrDefault(v => v.RmsId == rms);
        var jobs = _jobs.All();
        var activeJobs = jobs.Where(x => JobRules.IsActive(x.Status)).ToList();

        // 0. 本拍刚整表扫描过：业务行已删除、仍在池中未认领（New）的业务作业直接作废，免得先派给车再撤销（派了又撤）
        if (scanned)
        {
            foreach (var j in jobs.Where(x => x.Status == JobStatus.New && x.Kind != IntentKind.Charging
                         && x.JobId.StartsWith(JobPrefix, StringComparison.Ordinal) && !HasRow(x.JobId)).ToList())
            {
                try
                {
                    var res = await _coordinator.CancelJobAsync(j.JobId, _nowTick(), false, "业务行已删除（未认领）").ConfigureAwait(false);
                    Event($"作废孤儿作业 {j.JobId}：业务行已删除，{res.Reason}");
                }
                catch (Exception ex)
                {
                    Warn($"orphan-new:{j.JobId}", $"作废孤儿作业 {j.JobId} 失败（下一轮重试）：{ex.GetBaseException().Message}");
                }
            }
        }

        // 1. 收集本拍所有进度变化，一次事务批量回写 rms_tasks（消除逐条短事务与 SELECT Single）；含已回池（New）的作业，把业务行的状态和车号清回 0
        var progressBatch = new List<(BusinessTask Row, int Status, int RmsId)>();
        var arrivedMap = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var j in jobs.Where(x => x.Status == JobStatus.New || JobRules.IsActive(x.Status)))
        {
            if (j.Kind == IntentKind.Charging || !j.JobId.StartsWith(JobPrefix, StringComparison.Ordinal)) continue;
            if (!_byJob.TryGetValue(j.JobId, out var r) || r.Status >= 600) continue;
            bool arrived = j.RequestId is not null && await _moves.QueryRequestAsync(j.RequestId).ConfigureAwait(false) == RequestState.Completed;
            arrivedMap[j.JobId] = arrived;
            int rms = j.ClaimedBy ?? 0;
            int? want = j.Status switch
            {
                JobStatus.New => 0,
                JobStatus.Claimed or JobStatus.Queued => 1,
                JobStatus.Dispatched => arrived ? 2 : 1,
                JobStatus.PickedUp => arrived ? 4 : 3,
                JobStatus.ManualRequired when j.ClaimedBy is null => r.Status,   // 已与车解绑：只清车号，人工才能完成指令组
                _ => null,
            };
            if (want is int w)
            {
                int targetRms = w == 0 ? 0 : rms;
                if (w != r.Status || r.RmsId != targetRms)
                    progressBatch.Add((r, w, targetRms));
            }
        }
        if (progressBatch.Count > 0)
        {
            try
            {
                await _repo.UpdateProgressBatchAsync(progressBatch.Select(x => (x.Row.TaskNo, x.Status, x.RmsId)).ToList()).ConfigureAwait(false);
                foreach (var (r, w, targetRms) in progressBatch)
                    Remember(r with { Status = w, RmsId = targetRms });
            }
            catch (Exception ex)
            {
                Warn("batch-progress", $"rms_tasks 批量进度回写失败（{progressBatch.Count} 条，下一轮重试）：{ex.GetBaseException().Message}");
            }
        }

        // 2. 逐条处理充电到桩、孤儿、首次开始回告与原地取放
        foreach (var j in activeJobs)
        {
            try
            {
                if (j.Kind == IntentKind.Charging)
                {
                    if (j.Status == JobStatus.Dispatched && j.RequestId is not null && await _moves.QueryRequestAsync(j.RequestId).ConfigureAwait(false) == RequestState.Completed)
                    {
                        await _coordinator.ConfirmChargingStartedAsync(j.JobId, _nowTick()).ConfigureAwait(false);
                        Event($"充电到桩 {j.JobId}：车 {j.ClaimedBy}（{j.ChargerCode}）");
                    }
                    continue;
                }
                if (!j.JobId.StartsWith(JobPrefix, StringComparison.Ordinal)) continue;
                if (!_byJob.TryGetValue(j.JobId, out var r))
                {
                    if (_scanned && !HasRow(j.JobId)) await OrphanAsync(j, VehicleAsync).ConfigureAwait(false);   // 行还在、job_id 没写上的等补绑后再跟进
                    continue;
                }
                if (r.Status >= 600) continue;
                bool arrived = arrivedMap.TryGetValue(j.JobId, out var a) && a;
                int rms = j.ClaimedBy ?? 0;
                if (j.Status == JobStatus.Dispatched && j.Segment == 1 && rms > 0 && !_started.Contains(r.TaskNo))
                {
                    await _repo.StartedAsync(r).ConfigureAwait(false);
                    _started.Add(r.TaskNo);
                }
                string fail = j.Status == JobStatus.ManualRequired ? ManualText(j, r) : "";
                if (_failed.GetValueOrDefault(j.JobId, "") != fail)
                {
                    await _repo.FailedAsync(r, fail).ConfigureAwait(false);
                    _failed[j.JobId] = fail;
                }
                var mv = j.Status == JobStatus.ManualRequired && j.Segment == 2 && rms > 0 ? await VehicleAsync(rms).ConfigureAwait(false) : null;
                if (mv is { IdleConfirmed: true, Carrying: false } && mv.LastConfirmed.CellIdx == j.Dropoff.CellIdx)
                    await DropoffAsync(j, r, mv).ConfigureAwait(false);   // 车在终点、货已放下，只差收尾
                else if (mv is { IdleConfirmed: true } && await _coordinator.ResolveLoadedManualAsync(j.JobId, _nowTick()).ConfigureAwait(false))
                    Event($"待人工 {j.JobId}：车 {rms} 已空闲，{(mv.Carrying == true ? "货在车上，继续送货" : "车上没有货，已与车解绑")}");
                else if (j.Status == JobStatus.ManualRequired)
                    Warn($"manual:{j.JobId}", $"作业 {j.JobId}（rms_tasks {r.TaskNo}）{ManualText(j, r)}");
                else if (j.Status == JobStatus.Dispatched && j.Segment == 1 && arrived)
                    await PickupAsync(j, r, await VehicleAsync(rms).ConfigureAwait(false)).ConfigureAwait(false);
                else if (j.Status == JobStatus.PickedUp && arrived)
                    await DropoffAsync(j, r, await VehicleAsync(rms).ConfigureAwait(false)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Warn($"job:{j.JobId}", $"作业 {j.JobId} 桥接处理失败（下一轮重试）：{ex.GetBaseException().Message}");
            }
        }
    }

    /// <summary>作业待人工的原因（日志和 WMS 用同一句）</summary>
    private static string ManualText(JobRecord j, BusinessTask r) => j switch
    {
        { ClaimedBy: int rms } => $"车 {rms} 执行异常，待人工处理",
        { Segment: 1 } => $"起点 {r.StartCell} 没有取到货（取货空），请核对后完成指令组",
        _ => "已与车解绑、货不在车上，请核对货物位置后完成或删除指令组",
    };

    /// <summary>shk：段 1 到起点：顶升（车已载货则跳过）→ 起点货位回写 → status 3 → ConfirmPickup 提交段 2【迁移方案§2.3.12 E-3】。空顶不算取货</summary>
    private async Task PickupAsync(JobRecord j, BusinessTask r, VehicleView? v)
    {
        int rms = j.ClaimedBy!.Value;
        string key = j.JobId + "#1";
        if (_emptyLift.Contains(EmptyKey(j))) { await EmptyPickupAsync(j, r, rms).ConfigureAwait(false); return; }
        if (!_serviceDone.Contains(key) && v?.Load != LoadState.Loaded)
        {
            var res = await ServiceAsync(key, rms, MoveKind.PickUp).ConfigureAwait(false);
            if (res is null) return;
            if (!res.Ok) { Warn($"svc:{key}", $"作业 {j.JobId} 车 {rms} 取货（顶升）未完成：{res.Reason}，稍后重试"); return; }
            if (res.Empty) { _emptyLift.Add(EmptyKey(j)); return; }
        }
        _serviceDone.Add(key);
        EndService(key);
        await _repo.PickedUpAsync(r).ConfigureAwait(false);
        if (_onGoodsChanged != null && _codes.TryGetCell(r.StartCell, out int sc) && _map.Cells[sc].Type == CellType.Cell)
            await _onGoodsChanged(sc, false).ConfigureAwait(false);
        await _repo.UpdateProgressAsync(r.TaskNo, 3, rms).ConfigureAwait(false);
        Remember(r with { Status = 3, RmsId = rms });
        var o = await _coordinator.ConfirmPickupAsync(j.JobId, _nowTick()).ConfigureAwait(false);
        _serviceDone.Remove(key);
        if (o.Status == SubmitStatus.Rejected) Warn($"seg2:{j.JobId}", $"作业 {j.JobId} 段 2 提交被拒：{o.Reason}");
        Event($"取货完成 {j.JobId}：车 {rms} 在 {r.StartCell}，段 2 {o.Status}");
    }

    // 带认领版本：作业换车重派后不会沿用上一台车的空顶
    private static string EmptyKey(JobRecord j) => $"{j.JobId}#空{j.ClaimVersion}";

    /// <summary>空顶：先把空托板放下（升着不能走），再让车解绑、作业转待人工。起点货位不动，账实不符由人核对</summary>
    private async Task EmptyPickupAsync(JobRecord j, BusinessTask r, int rms)
    {
        string key = EmptyKey(j);
        if (!_serviceDone.Contains(key))
        {
            var res = await ServiceAsync(key, rms, MoveKind.DropOff).ConfigureAwait(false);
            if (res is null) return;
            if (!res.Ok) { Warn($"svc:{key}", $"作业 {j.JobId} 车 {rms} 空顶后放下托板未完成：{res.Reason}，稍后重试"); return; }
            _serviceDone.Add(key);
        }
        if (!await _coordinator.PickupEmptyAsync(j.JobId, _nowTick()).ConfigureAwait(false)) return;
        _serviceDone.Remove(key);
        _emptyLift.Remove(key);
        Event($"空顶 {j.JobId}：车 {rms} 在 {r.StartCell} 没有取到货，托板已放下，作业转待人工");
    }

    /// <summary>shk：段 2 到终点：放下（车已空载则跳过）→ 终点货位 + IO_CONTROL = 12 → 收尾删行 → ConfirmDropoff【迁移方案§2.3.12 E-3】</summary>
    private async Task DropoffAsync(JobRecord j, BusinessTask r, VehicleView? v)
    {
        int rms = j.ClaimedBy!.Value;
        string key = j.JobId + "#2";
        if (!_serviceDone.Contains(key) && v?.Load != LoadState.Empty)
        {
            var res = await ServiceAsync(key, rms, MoveKind.DropOff).ConfigureAwait(false);
            if (res is null) return;
            if (!res.Ok) { Warn($"svc:{key}", $"作业 {j.JobId} 车 {rms} 放货（放下）未完成：{res.Reason}，稍后重试"); return; }
        }
        _serviceDone.Add(key);
        EndService(key);
        if (!_dropWritten.Contains(j.JobId))
        {
            await _repo.DroppedAsync(r).ConfigureAwait(false);
            if (_onGoodsChanged != null && _codes.TryGetCell(r.EndCell, out int ec) && _map.Cells[ec].Type == CellType.Cell)
                await _onGoodsChanged(ec, true).ConfigureAwait(false);
            _dropWritten.Add(j.JobId);
        }
        await _repo.FinishAsync(r, rms).ConfigureAwait(false);
        Forget(r);
        _started.Remove(r.TaskNo);
        await _coordinator.ConfirmDropoffAsync(j.JobId, _nowTick()).ConfigureAwait(false);
        _serviceDone.Remove(key);
        _dropWritten.Remove(j.JobId);
        Event($"放货完成 {j.JobId}：车 {rms} 在 {r.EndCell}，业务已回写（IO_CONTROL = 12、T_DEVICE_TASK 推进、删行）");
    }

    /// <summary>
    /// shk：业务行已不在的活动作业：载货段已到终点且车已放下（收尾后、确认前中断）→ 补 ConfirmDropoff；未取货的 → 取消（行被删 = 业务取消）；其余载货中的只告警等人工【迁移方案§2.3.12 E-3】
    /// </summary>
    private async Task OrphanAsync(JobRecord j, Func<int, Task<VehicleView?>> vehicleAsync)
    {
        int now = _nowTick();
        bool loadedSeg = j.Status == JobStatus.PickedUp || j.Segment == 2;
        if (loadedSeg && !(j.Status == JobStatus.ManualRequired && j.ClaimedBy is null))
        {
            var v = j.ClaimedBy is int rms ? await vehicleAsync(rms).ConfigureAwait(false) : null;
            bool arrived = j.RequestId is not null && await _moves.QueryRequestAsync(j.RequestId).ConfigureAwait(false) == RequestState.Completed;
            if (v is not null && v.Load == LoadState.Empty && (arrived || v.LastConfirmed.CellIdx == j.Dropoff.CellIdx))
            {
                await _coordinator.ConfirmDropoffAsync(j.JobId, now).ConfigureAwait(false);
                Event($"补确认放货 {j.JobId}：业务已收尾（行已删），车 {j.ClaimedBy} 已放下");
            }
            // 业务行已删、车上也没有货：先解绑，下一拍按已解绑作业作废
            else if (j.Status == JobStatus.ManualRequired && v is { IdleConfirmed: true, Carrying: false } && await _coordinator.ResolveLoadedManualAsync(j.JobId, now).ConfigureAwait(false))
                Event($"孤儿 {j.JobId}：业务行已删除、车 {j.ClaimedBy} 上没有货，已与车解绑");
            else Warn($"orphan:{j.JobId}", $"作业 {j.JobId} 载货中但业务行已删除，请人工处理");
            return;
        }
        var res = await _coordinator.CancelJobAsync(j.JobId, now, false, "业务行已删除").ConfigureAwait(false);
        if (res.State == CancelJobState.Cancelled) Event($"取消 {j.JobId}：业务行已删除，作业已作废");
        else if (res.State == CancelJobState.Rejected) Warn($"orphan:{j.JobId}", $"作业 {j.JobId} 业务行已删除，取消被拒：{res.Reason}");
    }

    /// <summary>
    /// shk：原地服务一步（键 = 作业号#段）：没在途就发起并返回 null；在途未完成返回 null；完成返回结果（失败记重试时刻，到点前不再发起）【迁移方案§2.3.12 E-3】
    /// </summary>
    private async Task<VehicleServiceResult?> ServiceAsync(string key, int rms, MoveKind kind)
    {
        if (_svc.TryGetValue(key, out var s))
        {
            if (!s.Task.IsCompleted) return null;
            _svc.Remove(key);
            VehicleServiceResult res;
            try { res = await s.Task.ConfigureAwait(false); }
            catch (Exception ex) { res = new VehicleServiceResult(false, ex.GetBaseException().Message ?? "原地服务异常"); }
            if (!res.Ok) _retryAt[key] = _utcNow().AddMilliseconds(_opt.ServiceRetryMs);
            return res;
        }
        if (_retryAt.TryGetValue(key, out var at) && _utcNow() < at) return null;
        _retryAt.Remove(key);
        _svc[key] = (kind, _service(rms, kind));
        Event($"原地{(kind == MoveKind.PickUp ? "取货（顶升）" : "放货（放下）")} {key}：车 {rms}");
        return null;
    }

    /// <summary>shk：本段原地服务已有定论（车报完成，或车已是目标载货状态）：清掉在途 / 重试记录，避免残留结果被后续误用【迁移方案§2.3.12 E-3】</summary>
    private void EndService(string key)
    {
        _svc.Remove(key);
        _retryAt.Remove(key);
    }

    /// <summary>作业的业务行是否还在：已绑定的，或作业已建但 job_id 还没写上的（回写失败 / 没更新到，等下一轮补绑）。只有都不是才算“业务行已删除”</summary>
    private bool HasRow(string jobId) => _byJob.ContainsKey(jobId)
        || (long.TryParse(jobId.AsSpan(JobPrefix.Length), out long taskNo) && _rows.TryGetValue(taskNo, out var r) && r.JobId is null);

    private void Remember(BusinessTask r)
    {
        _rows[r.TaskNo] = r;
        if (r.JobId != null) _byJob[r.JobId] = r;
    }

    private void Forget(BusinessTask r)
    {
        _rows.Remove(r.TaskNo);
        if (r.JobId != null) { _byJob.Remove(r.JobId); _failed.Remove(r.JobId); }
    }

    private void Event(string s)
    {
        lock (_events)
        {
            _events.Add(s);
            if (_events.Count > 2000) _events.RemoveRange(0, _events.Count - 2000);
        }
        _info(s);
    }

    /// <summary>shk：按键限频告警（同一键 WarnRepeatSec 秒内只报一次）</summary>
    private void Warn(string key, string s)
    {
        var now = _utcNow();
        if (_warned.TryGetValue(key, out var last) && (now - last).TotalSeconds < _opt.WarnRepeatSec) return;
        _warned[key] = now;
        lock (_events) _events.Add("告警：" + s);
        _warn(s);
    }
}
