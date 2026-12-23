using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Commands;
// 迁移期旧系统桥接（防腐层）：只为对接旧表 / 旧作业 / 旧人工入口而存在；旧系统下线后整个 Legacy 目录删除（2026-12-09 DDD 重构集中到此）
using Kean.Domain.Kernel.Vehicles;

namespace Kean.Domain.Kernel.Legacy;

/// <summary>
/// shk：业务桥接（Active）：rms_tasks ⇄ 内核作业库。旧链路 IO_CONTROL → T_DEVICE_TASK → rms_tasks（InstructionGenerate / InstructionSend / AutoGetManageTask）照跑，
/// shk：桥接接替 Active 下被门控跳过的旧作业的业务部分（选车、推进、取放确认、完成回写、取消 / 改车），角色等同 demo 的 DemoBusinessDriver。
/// shk：① 入池：status = 0、job_id 空、task_kind ∈ {0,1,2,3} → 格码换全局格 → JobRecord（作业号 RMS-{Task_no}，优先级 = task_level，下单时间 = create_time）→ 作业库 Add → 条件回写 job_id；
/// shk：   作业号由 Task_no 决定，Add 成功、回写失败的下一轮直接补回写（幂等，重启不重复入池；补上之前作业可能已派出，按“业务行还在”处理，不作废、不写进度）。task_kind 5 / 97～100 不进内核（E-Q6）、指定车任务不入池（用户确认），只告警。
/// shk：② 进度回写（按作业状态推出、不一致才写）：认领 → 1 + 车号；段 1 到起点 → 2；取货确认后 → 3；段 2 到终点 → 4；回池 → 0、清车号。
/// shk：③ 取放：段完成后经网关原地服务顶升 / 放下（用户确认：网关加原地服务入口，内核不改）；做没做完只认本次认领那条指令的结果（任务号一致、taskResult = 0、托板到位），
/// shk：   重启后先查指令台账，没有完成记录就转人工，不按车上有没有货推断；
/// shk：   取货 → 起点货位回写 → status 3 → ConfirmPickup（提交段 2），顶升后有货开关报无货则原地不动、在任务上提示（托板不放、不解绑），报有货后自动接着送；放货 → 终点货位 + 条码 + IO_CONTROL = 12 → 收尾（T_DEVICE_TASK 推进、UpdateVehicle、删行，E-Q7）→ ConfirmDropoff。
/// shk：   先业务回写、后确认作业：崩在中间重启后作业仍在，按"放货指令已完成 + 行已删"补确认，不重复回写 WMS。
/// 待人工的搬运作业停在当前步骤（rms_tasks.status：2 取货 / 3 载货去终点 / 4 放货），由人确认已完成、重做、解绑或重新绑车（ManualStepAsync）。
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
    private readonly Func<int, MoveKind, long, Task<VehicleServiceResult>> _service;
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
    private readonly SemaphoreSlim _gate = new(1, 1);   // 桥接拍与人工处理步骤互斥
    private readonly Dictionary<string, (MoveKind Kind, Task<VehicleServiceResult> Task)> _svc = new(StringComparer.Ordinal);   // shk：在途原地服务（作业号#段 → 动作 + 结果；按段区分，取货的结果不会被当成放货）
    private readonly Dictionary<string, DateTime> _retryAt = new(StringComparer.Ordinal);                                        // shk：原地服务失败后的重试时刻（作业号#段）
    private readonly HashSet<string> _serviceDone = new(StringComparer.Ordinal);    // shk：本进程内已成功的原地服务（作业号#段），防止回写失败重试时重复顶升 / 放下
    private readonly HashSet<long> _started = new();                              // 【TCP车辆链路补齐方案 §6】已回告“任务开始”的业务任务号（本进程去重；跨重启由仓储 start_time 条件写入去重）
    private readonly Dictionary<string, string> _failed = new(StringComparer.Ordinal);   // 已写给 WMS 的待人工原因（作业号 → 原因），变了才再写
    private readonly HashSet<string> _dropWritten = new(StringComparer.Ordinal);    // shk：放货回写（货位 / IO_CONTROL）已成功的作业，收尾失败重试时不再重复通知 WMS
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _cancelledBy = new(StringComparer.Ordinal);   // 人工取消的作业 → 取消人，结束业务单时写进控制单历史
    private readonly Dictionary<string, DateTime> _warned = new(StringComparer.Ordinal);
    private readonly List<string> _events = new();
    private readonly Func<int, bool, Task>? _onGoodsChanged;
    private readonly IStationCheckPort? _stations;
    private Task _stationTask = Task.CompletedTask;

    /// <summary>shk：构造：依赖都由 StartKernel 的 Active 组装传入（网关原地服务、内核快照、执行器、作业库、移动网关）【迁移方案§2.3.12 E-3】</summary>
    public BusinessBridge(SiteMap map, CellCodeIndex codes, IBusinessTaskPort repo, IJobStore jobs, DispatchCoordinator coordinator, IMoveGateway moves,
                          Func<int, MoveKind, long, Task<VehicleServiceResult>> service, Func<Task<IReadOnlyList<VehicleView>>> vehicles,
                          Func<int> nowTick, Func<DateTime> utcNow, BridgeOptions options, Action<string>? info = null, Action<string>? warn = null,
                          Func<int, bool, Task>? onGoodsChanged = null, IStationCheckPort? stations = null)
    {
        _map = map; _codes = codes; _repo = repo; _jobs = jobs; _coordinator = coordinator; _moves = moves;
        _service = service; _vehicles = vehicles; _nowTick = nowTick; _utcNow = utcNow; _opt = options;
        _info = info ?? (_ => { });
        _warn = warn ?? (_ => { });
        _onGoodsChanged = onGoodsChanged;
        _stations = stations;
    }

    /// <summary>记下作业的取消人；null = 取消没成，清掉</summary>
    public void NoteCancelledBy(string jobId, string? cancelledBy)
    {
        if (cancelledBy is null) _cancelledBy.TryRemove(jobId, out _);
        else _cancelledBy[jobId] = cancelledBy;
    }

    /// <summary>人工取消已接受：业务行写成 900，车还在收尾时重启也会接着取消，不会又派出去</summary>
    public async Task MarkCancelledAsync(string jobId)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_byJob.TryGetValue(jobId, out var r) || r.Status >= 600) return;   // 充电、移位作业，或业务行已处理
            await _repo.UpdateProgressAsync(r.TaskNo, 900, r.RmsId).ConfigureAwait(false);
            Remember(r with { Status = 900 });
        }
        catch (Exception ex) { Warn($"mark:{jobId}", $"作业 {jobId} 已取消，但业务行没有写成 900：{ex.GetBaseException().Message}"); }
        finally { _gate.Release(); }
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
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return;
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
            if (scanned && _stations is not null && _stationTask.IsCompleted) _stationTask = CheckStationsAsync(_stations);   // 后台读，设备慢不拖住取放货；没读完不开下一次
            await WriteRemarksAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Warn("tick", $"业务桥接本拍异常：{ex.GetBaseException().Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    // ============================== 扫描：入池 / 取消 / 改车 ==============================

    /// <summary>shk：整表扫描 rms_tasks：未入池的按规则收集后单事务批量绑定；已入池的处理 900 / 600 与作业库对不上的情况【迁移方案§2.3.12 E-3】</summary>
    private async Task ScanAsync()
    {
        var rows = await _repo.ScanAsync().ConfigureAwait(false);
        _rows = rows.GroupBy(r => r.TaskNo).ToDictionary(g => g.Key, g => g.First());
        _byJob = _rows.Values.Where(r => r.JobId != null).GroupBy(r => r.JobId!).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        await UpdatePlannedAsync().ConfigureAwait(false);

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

    /// <summary>
    /// 把还没做完的出入库单交给派车执行器排先后：WMS 控制单（货可能还在输送线上）加上四向车任务。
    /// 只看四向车任务会漏：外侧的货常比里侧先变成四向车任务，那时里侧的单还只在 IO_CONTROL 里
    /// </summary>
    private async Task UpdatePlannedAsync()
    {
        var controls = await _repo.OpenControlsAsync().ConfigureAwait(false);
        var rows = _rows.Values.Where(r => !r.Ended).ToList();
        var picked = rows.Where(r => r.Status == 3 || r.Status == 4).Select(r => r.RelativeTaskNo).ToHashSet();   // 已取走：起点不再算待出库
        var incoming = new Dictionary<int, PlannedCargo>();
        var outgoing = new Dictionary<int, PlannedCargo>();
        void Add(Dictionary<int, PlannedCargo> to, string? code, string? barcode)
        {
            if (string.IsNullOrEmpty(code) || !_codes.TryGetCell(code, out int cell) || _map.Cells[cell].Type != CellType.Cell) return;
            to.TryAdd(cell, new PlannedCargo(barcode));
        }
        foreach (var c in controls)
        {
            Add(incoming, c.EndCell, c.Barcode);
            if (!picked.Contains(c.ControlId)) Add(outgoing, c.StartCell, c.Barcode);
        }
        foreach (var r in rows)
        {
            Add(incoming, r.EndCell, r.Barcode);
            if (r.Status is not (3 or 4)) Add(outgoing, r.StartCell, r.Barcode);
        }
        _coordinator.SetPlanned(incoming, outgoing);
    }

    /// <summary>现读各任务要用的站台能不能取放货，交给派车执行器放行：没派车的查起点，没放完的查终点</summary>
    private async Task CheckStationsAsync(IStationCheckPort stations)
    {
        try
        {
            long stamp = _coordinator.StationStamp;
            var items = new Dictionary<StationCheckRequest, (string JobId, bool Drop)>();
            foreach (var r in _rows.Values.Where(r => r.JobId is not null && !r.Ended))
            {
                if (_jobs.Get(r.JobId!) is not { Status: not (JobStatus.Completed or JobStatus.Cancelled) } j) continue;
                if (j.Status == JobStatus.New && PortGate.IsPort(_map, j.Pickup.CellIdx)) items[new(r.TaskNo, r.StartCell, false)] = (j.JobId, false);
                if (PortGate.IsPort(_map, j.Dropoff.CellIdx)) items[new(r.TaskNo, r.EndCell, true)] = (j.JobId, true);
            }
            var results = items.Count == 0 ? new Dictionary<StationCheckRequest, StationResult>() : await stations.CheckAsync(items.Keys.ToList()).ConfigureAwait(false);
            foreach (var x in results.Where(x => x.Value.State == StationState.Unreadable).DistinctBy(x => x.Key.CellCode))
                Warn($"station:{x.Key.CellCode}", $"站台 {x.Key.CellCode} 检测不了，先不放行：{x.Value.Detail}");
            _coordinator.SetStations(results.ToDictionary(x => items[x.Key], x => x.Value.State), stamp);
        }
        catch (Exception ex) { Warn("stations", $"站台检测失败，先不放行：{ex.GetBaseException().Message}"); }
    }

    /// <summary>等待原因写进 rms_tasks.remark：只存代码和参数（JSON），文字由前端按语言翻译；原因变了才写，不等了写回 "-"</summary>
    private async Task WriteRemarksAsync()
    {
        var waits = _coordinator.WaitsSnapshot();
        var changed = new List<(BusinessTask Row, string Remark)>();
        foreach (var r in _rows.Values.Where(r => r.JobId != null))
        {
            string want = waits.TryGetValue(r.JobId!, out var w) ? RemarkOf(w) : "-";
            if (want != r.Remark && (want != "-" || r.Remark?.StartsWith('{') == true)) changed.Add((r, want));
        }
        if (changed.Count == 0) return;
        await _repo.UpdateRemarksAsync(changed.Select(x => (x.Row.TaskNo, x.Remark)).ToList()).ConfigureAwait(false);
        foreach (var (r, remark) in changed) Remember(r with { Remark = remark });
    }

    private string RemarkOf(TaskWait w) => System.Text.Json.JsonSerializer.Serialize(
        new { code = w.Code, cell = w.Cell is int c ? _codes.CodeOf(c) : null, barcode = w.Barcode, rmsId = w.RmsId, since = w.IsPort ? w.Since?.ToString("MM-dd HH:mm") : null },
        new System.Text.Json.JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    /// <summary>人工改终点：货位要空着、没分配给别人；还没开始送的任务才能改。改完由派车执行器按新终点重新判断能不能放</summary>
    public async Task<(bool Done, string Message)> ChangeEndAsync(string jobId, string? cellCode)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_jobs.Get(jobId) is not { Kind: IntentKind.Transport } j || !_byJob.TryGetValue(jobId, out var r)) return (false, "作业不存在，或业务单已删除");
            if (r.Status >= 600) return (false, "业务单已要求取消或改车，不能改终点");
            if (j.Status is not (JobStatus.New or JobStatus.ManualRequired) && !_coordinator.IsHolding(jobId)) return (false, "作业正在执行，不能改终点");
            string code = cellCode?.Trim() ?? "";
            if (!_codes.TryGetCell(code, out int cell)) return (false, $"货位 {code} 不存在");
            if (await _coordinator.RejectNewDropoffAsync(j, cell).ConfigureAwait(false) is { } bad) return (false, $"不能改到 {code}：{bad}");
            if (await _coordinator.ChangeDropoffAsync(jobId, new PoseGoal(_map.LayerOf(cell), cell), _nowTick()).ConfigureAwait(false) is { } no) return (false, no);
            try { await _repo.ChangeEndAsync(r, code).ConfigureAwait(false); }
            catch { await _coordinator.ChangeDropoffAsync(jobId, j.Dropoff, _nowTick()).ConfigureAwait(false); throw; }   // 库没改成：作业改回原终点
            Remember(r with { EndCell = code });
            Event($"人工改终点 {jobId}：{r.EndCell} → {code}");
            return (true, $"作业 {jobId} 的终点已从 {r.EndCell} 改为 {code}");
        }
        finally { _gate.Release(); }
    }

    /// <summary>校验未入池行并在作业库建作业，返回待批量回写 rms_tasks.job_id 的作业号（不合格返回 null）；作业已建、上次没绑上的直接补绑</summary>
    private async Task<string?> PrepareIntakeAsync(BusinessTask r)
    {
        string jobId = JobIdOf(r.TaskNo);
        // 作业已建但 job_id 没写上：不再看业务状态，先补绑（期间作业可能已派出，业务也可能已取消 / 改车，绑上后按已入池的行处理）
        if (_jobs.Get(jobId) is { Status: not (JobStatus.Completed or JobStatus.Cancelled) }) return jobId;
        if (r.Ended)   // 还没入池就取消或人工完成：没有作业要收，直接删行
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
        // 任务号会循环使用：同号的旧作业已结束，下单时间对不上就是新单，重建作业；对得上的是同一单（没绑上就结束了），补绑后按已结束处理
        var job = NewJob(jobId, r, from, to);
        if (_jobs.Get(jobId)?.OrderTimeUtc != job.OrderTimeUtc) await _jobs.AddAsync(job).ConfigureAwait(false);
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

    /// <summary>shk：已入池的业务行：处理取消（900）/ 人工完成（901）/ 改车（600），以及作业库里查不到或已作废的作业【迁移方案§2.3.12 E-3】</summary>
    private async Task BoundRowAsync(BusinessTask r)
    {
        var j = _jobs.Get(r.JobId!);
        int now = _nowTick();
        if (r.Ended || j?.Status == JobStatus.Cancelled)
        {
            var res = j is null || j.Status == JobStatus.Cancelled ? null : await _coordinator.CancelJobAsync(r.JobId!, now, false, $"业务取消（rms_tasks {r.TaskNo} status = {r.Status}）").ConfigureAwait(false);
            j = _jobs.Get(r.JobId!);
            if (j is null || j.Status == JobStatus.Cancelled)
            {
                await _repo.CancelledAsync(r, _cancelledBy.GetValueOrDefault(r.JobId!)).ConfigureAwait(false);
                NoteCancelledBy(r.JobId!, null);
                Forget(r);
                Event($"{(r.Status == 901 ? "人工完成" : "取消")} {r.JobId}：作业已作废，业务行已删除");
            }
            else if (res is { State: CancelJobState.Rejected })
            {
                Warn($"cancel:{r.TaskNo}", $"rms_tasks {r.TaskNo} 取消被拒：{res.Reason}");
                await HoldLoadedAsync(j, "业务要求取消，但货已在车上").ConfigureAwait(false);
            }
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
            if (res.State == CancelJobState.Rejected)
            {
                Warn($"reassign:{r.TaskNo}", $"rms_tasks {r.TaskNo} 改车被拒：{res.Reason}");
                await HoldLoadedAsync(j, "业务要求改车，但货已在车上").ConfigureAwait(false);
            }
            if (_jobs.Get(r.JobId!)?.Status == JobStatus.New)
            {
                await _repo.UpdateProgressAsync(r.TaskNo, 0, 0).ConfigureAwait(false);
                Remember(r with { Status = 0, RmsId = 0 });
                Event($"改车 {r.JobId}：已关闭认领回池，重新选车");
            }
        }
    }

    /// <summary>业务行已写成取消 / 改车就不再往下跟进：货在车上的转人工，不能让车载着货停在那没人管</summary>
    private Task HoldLoadedAsync(JobRecord j, string why) =>
        j.Segment == 2 && j.Status != JobStatus.ManualRequired ? _coordinator.HoldForManualAsync(j.JobId, _nowTick(), why) : Task.CompletedTask;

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
                // 业务已要求取消 / 改车：不再往下做。取货指令已经发出去的要先收完，否则取消一直被拒、车一直卡在起点
                if (r.Status >= 600 && !(j is { Status: JobStatus.Dispatched, Segment: 1 }
                    && (await _coordinator.TasksOfJob(j.JobId).ConfigureAwait(false)).Any(t => t.IsServiceOf(DeviceTaskKind.PickUp, j.ClaimVersion)))) continue;
                int rms = j.ClaimedBy ?? 0;
                bool arrived = r.Status >= 600 || arrivedMap.TryGetValue(j.JobId, out var a) && a;   // 取货指令发出前车已到起点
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
                if (j is { Status: JobStatus.ManualRequired, Segment: 1 } && await VehicleAsync(rms).ConfigureAwait(false) is { IdleConfirmed: true, Carrying: true } pv
                    && pv.LastConfirmed.CellIdx == j.Pickup.CellIdx
                    && (await _coordinator.TasksOfJob(j.JobId).ConfigureAwait(false)).Any(t => t.IsServiceOf(DeviceTaskKind.PickUp, j.ClaimVersion) && t.Status == DeviceTaskStatus.Completed))
                    await FinishPickupAsync(j, r, rms).ConfigureAwait(false);   // 取货指令做完了、只是当时开关报无货：现在报有货，接着送
                else if (j.Status == JobStatus.ManualRequired)
                    Warn($"manual:{j.JobId}", $"作业 {j.JobId}（rms_tasks {r.TaskNo}）{ManualText(j, r)}");
                else if (j.Status == JobStatus.Dispatched && j.Segment == 1 && arrived)
                    await PickupAsync(j, r, await VehicleAsync(rms).ConfigureAwait(false)).ConfigureAwait(false);
                else if (j.Status == JobStatus.PickedUp && arrived && !_coordinator.IsHolding(j.JobId))   // 刚改去空货位等的不放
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
        { ClaimedBy: int rms } => $"车 {rms} 停在第 {StepOf(j, r)} 步（{StepName(StepOf(j, r))}），请到现场核对后处理",
        { Segment: 1 } => $"起点 {r.StartCell} 没有取到货，请核对后人工完成",
        _ => "已与车解绑，请核对货物位置后重新绑车，或人工完成 / 取消",
    };

    /// <summary>待人工的搬运作业停在第几步：取自 rms_tasks.status（2 取货、3 载货去终点、4 放货）；第 1 步出问题自动退回排队，不会停在那里</summary>
    private static int StepOf(JobRecord j, BusinessTask r) => j.Segment == 1 ? 2 : r.Status == 4 ? 4 : 3;
    private static string StepName(int step) => step switch { 2 => "取货", 3 => "载货去终点", _ => "放货" };

    private static string ServiceKey(JobRecord j) => $"{j.JobId}#{j.Segment}#{j.ClaimVersion}";   // 带认领版本：重做步骤后不沿用上一次的结果

    /// <summary>shk：段 1 到起点：顶升（车已载货则跳过）→ 起点货位回写 → status 3 → ConfirmPickup 提交段 2【迁移方案§2.3.12 E-3】。车的有货开关报无货不算取到</summary>
    private async Task PickupAsync(JobRecord j, BusinessTask r, VehicleView? v)
    {
        int rms = j.ClaimedBy!.Value;
        string key = ServiceKey(j);
        if (!_serviceDone.Contains(key))
        {
            var res = await ServiceAsync(key, j, MoveKind.PickUp, v).ConfigureAwait(false);
            if (res is null || await ServiceFailedAsync(key, j, "取货（顶升）", res).ConfigureAwait(false)) return;
            if (res.Empty)   // 车和托板都不动，停在这一步；开关报有货后由 ProgressAsync 接着往下走
            {
                await _coordinator.HoldForManualAsync(j.JobId, _nowTick(), "取完货，车的有货开关报无货", alarm: false).ConfigureAwait(false);
                return;
            }
            _serviceDone.Add(key);
        }
        await FinishPickupAsync(j, r, rms).ConfigureAwait(false);
        _serviceDone.Remove(key);
    }

    /// <summary>取货已完成（指令完成，或人工确认）：起点货位回写 → status 3 → ConfirmPickup 提交段 2</summary>
    private async Task FinishPickupAsync(JobRecord j, BusinessTask r, int rms)
    {
        await _repo.PickedUpAsync(r).ConfigureAwait(false);
        if (_onGoodsChanged != null && _codes.TryGetCell(r.StartCell, out int sc) && _map.Cells[sc].Type == CellType.Cell)
            await _onGoodsChanged(sc, false).ConfigureAwait(false);
        await _repo.UpdateProgressAsync(r.TaskNo, 3, rms).ConfigureAwait(false);
        Remember(r with { Status = 3, RmsId = rms });
        var o = await _coordinator.ConfirmPickupAsync(j.JobId, _nowTick()).ConfigureAwait(false);
        if (o.Status == SubmitStatus.Rejected) Warn($"seg2:{j.JobId}", $"作业 {j.JobId} 段 2 提交被拒：{o.Reason}");
        Event($"取货完成 {j.JobId}：车 {rms} 在 {r.StartCell}，段 2 {o.Status}");
    }

    /// <summary>shk：段 2 到终点：放下 → 终点货位 + IO_CONTROL = 12 → 收尾删行 → ConfirmDropoff【迁移方案§2.3.12 E-3】</summary>
    private async Task DropoffAsync(JobRecord j, BusinessTask r, VehicleView? v)
    {
        int rms = j.ClaimedBy!.Value;
        string key = ServiceKey(j);
        if (!_serviceDone.Contains(key))
        {
            var res = await ServiceAsync(key, j, MoveKind.DropOff, v).ConfigureAwait(false);
            if (res is null || await ServiceFailedAsync(key, j, "放货（放下）", res).ConfigureAwait(false)) return;
            _serviceDone.Add(key);
        }
        await FinishDropoffAsync(j, r, rms).ConfigureAwait(false);
        _serviceDone.Remove(key);
    }

    /// <summary>放货已完成（指令完成，或人工确认）：终点货位 + IO_CONTROL = 12 → 收尾删行 → ConfirmDropoff</summary>
    private async Task FinishDropoffAsync(JobRecord j, BusinessTask r, int rms)
    {
        if (!_dropWritten.Contains(j.JobId))
        {
            await _repo.DroppedAsync(r).ConfigureAwait(false);
            if (_onGoodsChanged != null && _codes.TryGetCell(r.EndCell, out int ec) && _map.Cells[ec].Type == CellType.Cell)
                await _onGoodsChanged(ec, true).ConfigureAwait(false);
            _dropWritten.Add(j.JobId);
        }
        await _repo.FinishAsync(r, rms).ConfigureAwait(false);
        Forget(r);
        await _coordinator.ConfirmDropoffAsync(j.JobId, _nowTick()).ConfigureAwait(false);
        _dropWritten.Remove(j.JobId);
        Event($"放货完成 {j.JobId}：车 {rms} 在 {r.EndCell}，业务已回写（IO_CONTROL = 12、T_DEVICE_TASK 推进、删行）");
    }

    /// <summary>
    /// shk：业务行已不在的活动作业：放货指令已完成（收尾后、确认前中断）→ 补 ConfirmDropoff；未取货的 → 取消（行被删 = 业务取消）；其余载货中的只告警，人工确认解绑后作废【迁移方案§2.3.12 E-3】
    /// </summary>
    private async Task OrphanAsync(JobRecord j, Func<int, Task<VehicleView?>> vehicleAsync)
    {
        int now = _nowTick();
        bool loadedSeg = j.Status == JobStatus.PickedUp || j.Segment == 2;
        if (loadedSeg && !(j.Status == JobStatus.ManualRequired && j.ClaimedBy is null))
        {
            var v = j.ClaimedBy is int rms ? await vehicleAsync(rms).ConfigureAwait(false) : null;
            if (v is { IdleConfirmed: true, Carrying: false }
                && (await _coordinator.TasksOfJob(j.JobId).ConfigureAwait(false)).Any(t => t.IsServiceOf(DeviceTaskKind.DropOff, j.ClaimVersion) && t.Status == DeviceTaskStatus.Completed))
            {
                await _coordinator.ConfirmDropoffAsync(j.JobId, now).ConfigureAwait(false);
                Event($"补确认放货 {j.JobId}：业务已收尾（行已删），车 {j.ClaimedBy} 已放下");
            }
            else Warn($"orphan:{j.JobId}", $"作业 {j.JobId} 载货中但业务行已删除，请人工核对货物后确认解绑");
            return;
        }
        var res = await _coordinator.CancelJobAsync(j.JobId, now, false, "业务行已删除").ConfigureAwait(false);
        if (res.State == CancelJobState.Cancelled) Event($"取消 {j.JobId}：业务行已删除，作业已作废");
        else if (res.State == CancelJobState.Rejected) Warn($"orphan:{j.JobId}", $"作业 {j.JobId} 业务行已删除，取消被拒：{res.Reason}");
    }

    /// <summary>
    /// shk：原地服务一步（键 = 作业号#段#认领版本）：没在途就发起并返回 null；在途未完成返回 null；完成返回结果（没发出去的记重试时刻，到点前不再发起）【迁移方案§2.3.12 E-3】
    /// 发起前先查台账：本次认领已经发过这条指令（重启前发的）就按它的结果算，不重发
    /// </summary>
    private async Task<VehicleServiceResult?> ServiceAsync(string key, JobRecord j, MoveKind kind, VehicleView? v)
    {
        int rms = j.ClaimedBy!.Value;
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
        var sent = (await _coordinator.TasksOfJob(j.JobId).ConfigureAwait(false))
            .FirstOrDefault(t => t.IsServiceOf(kind == MoveKind.PickUp ? DeviceTaskKind.PickUp : DeviceTaskKind.DropOff, j.ClaimVersion));
        if (sent is { Status: DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted }) return null;   // 执行器还在和车对账
        if (sent is not null && sent.Status != DeviceTaskStatus.Completed) return new VehicleServiceResult(false, "指令已下发，但没有完成记录", NeedManual: true);
        if (sent is not null)
            return v is not { IdleConfirmed: true } ? null   // 车还没报空闲：托板和货物状态不作数
                : v.Carrying == false == (kind == MoveKind.DropOff) ? new VehicleServiceResult(true, "台账已记完成", Empty: kind == MoveKind.PickUp && v.Carrying is null)
                : new VehicleServiceResult(false, $"指令已完成，但车的托板{(kind == MoveKind.DropOff ? "不在低位" : "在低位")}", NeedManual: true);
        _svc[key] = (kind, _service(rms, kind, j.ClaimVersion));
        Event($"原地{(kind == MoveKind.PickUp ? "取货（顶升）" : "放货（放下）")} {key}：车 {rms}");
        return null;
    }

    /// <summary>原地服务失败的处理：指令没做完或结果不明 → 停在当前步骤转人工；没发出去 → 稍后重试。返回是否失败</summary>
    private async Task<bool> ServiceFailedAsync(string key, JobRecord j, string what, VehicleServiceResult res)
    {
        if (res.Ok) return false;
        if (res.NeedManual) await _coordinator.HoldForManualAsync(j.JobId, _nowTick(), $"{what}没有完成：{res.Reason}").ConfigureAwait(false);
        else Warn($"svc:{key}", $"作业 {j.JobId} 车 {j.ClaimedBy} {what}没有下发：{res.Reason}，稍后重试");
        return true;
    }

    // ============================== 人工处理停住的步骤 ==============================

    /// <summary>
    /// 待人工搬运作业的 3 个人工动作：ResendJob 重发、UnbindJob 确认解绑、RebindJob 重新绑定原来的车。
    /// 重发：系统知道停在第几步，loaded 是人到现场确认的货物位置（true = 在车上），两者决定接着做下一步还是重做这一步。
    /// 车的位置、托板要和人说的一致（取货这一步还要看有货开关），对不上就拒绝并说明；没有强制执行
    /// </summary>
    public async Task<(bool Done, string Message)> ManualStepAsync(KernelManualAction action, string jobId, bool? loaded = null)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_jobs.Get(jobId) is not { Kind: IntentKind.Transport, Status: JobStatus.ManualRequired } j) return (false, "作业不在待人工状态");
            bool rebind = action == KernelManualAction.RebindJob;
            if (rebind && j.ClaimedBy is int bound) return (false, $"作业已经绑定车 {bound}");
            // 解绑后作业上没有车号了，原来的车从指令记录里找（最近一条指令是哪台车做的）
            int? car = rebind ? (await _coordinator.TasksOfJob(jobId).ConfigureAwait(false)).FirstOrDefault()?.RmsId : j.ClaimedBy;
            if (car is not int rms) return (false, rebind ? "没有这个作业的指令记录，找不到原来的车" : "作业已与车解绑，请先重新绑定车");
            var v = (await _vehicles().ConfigureAwait(false)).FirstOrDefault(x => x.RmsId == rms);
            if (action == KernelManualAction.UnbindJob)
            {
                if (v is { IdleConfirmed: true, Carrying: not false }) return (false, $"车 {rms} 的托板还没放下，请先把货和托板放下，或重发");
                return await _coordinator.UnbindAsync(jobId, _nowTick()).ConfigureAwait(false) is { } no ? (false, no) : (true, $"作业 {jobId} 已与车 {rms} 解绑，请核对货物后取消或完成作业");
            }
            if (!_byJob.TryGetValue(jobId, out var r)) return (false, "业务单已删除，只能确认解绑");
            if (r.Status >= 600) return (false, "业务单已要求取消或改车，只能确认解绑");
            if (v is null) return (false, $"车 {rms} 未在内核登记");
            if (!v.Online) return (false, $"车 {rms} 不在线");
            if (!v.IdleConfirmed || v.RouteId is not null) return (false, $"车 {rms} 没有报空闲（当前 {v.State}），请先处理故障并复位，等车停稳");
            int step = StepOf(j, r);
            bool atStart = v.LastConfirmed.CellIdx == j.Pickup.CellIdx, atEnd = v.LastConfirmed.CellIdx == j.Dropoff.CellIdx;
            string head = $"第 {step} 步（{StepName(step)}）";
            // 取货这一步要看有货开关；取完货以后只看托板
            string? CargoBad(bool want) => !want ? v.Carrying == false ? null : "车的托板不在低位"
                : v.Carrying == false ? "车的托板不在上位"
                : step == 2 && v.Carrying is null ? "取完货后车的有货开关报无货，请先处理开关（报有货后会自动出发）" : null;

            if (rebind)
            {
                if ((step == 2 ? atStart ? null : $"车不在起点 {r.StartCell}" : CargoBad(true)) is { } bad) return (false, $"不能绑定原来的车 {rms}：{bad}");
                return await _coordinator.RebindAsync(jobId, rms, _nowTick()).ConfigureAwait(false) is { } no ? (false, no) : (true, $"作业 {jobId} 已绑定原来的车 {rms}，停在{head}，请点重发继续");
            }

            if (loaded is not bool onCar) return (false, "请先到现场确认货在车上，还是不在车上");
            string? refuse = CargoBad(onCar)
                ?? (step == 2 ? atStart ? null : $"车不在起点 {r.StartCell}"
                : onCar || atEnd ? null : $"货不在车上，车也不在终点 {r.EndCell}；请把货放回车上再重发，或确认解绑");
            if (refuse is not null) return (false, $"不能重发{head}：{refuse}");
            // 取货时货已在车上、送货时货已放到终点 = 这一步人工做完了，接着往下走；否则重做这一步（已在终点的会立即到位，接着放货）
            bool done = step == 2 ? onCar : !onCar;
            if (!done)
            {
                if (await _coordinator.RedoStepAsync(jobId, _nowTick()).ConfigureAwait(false) is { } no) return (false, no);
            }
            else if (step == 2) await FinishPickupAsync(j, r, rms).ConfigureAwait(false);
            else await FinishDropoffAsync(j, r, rms).ConfigureAwait(false);
            string message = !done ? $"车 {rms} 重新开始{head}" : step == 2 ? "已确认取货完成，车去终点" : "已确认货放到终点，作业完成";
            Event($"人工重发 {jobId}：{message}");
            return (true, message);
        }
        finally { _gate.Release(); }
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
        _started.Remove(r.TaskNo);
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
