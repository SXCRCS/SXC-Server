using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Vehicles;

namespace Kean.Domain.Kernel.Legacy;

/// <summary>
/// 业务桥接：rms_tasks ⇄ 内核作业库。独立循环（Kernel:Bridge:TickMs），不在内核 Pump 线程上，业务库读写不拖慢内核；所有写入可重复执行，失败只告警、下一轮重试。
/// ① 入池：status = 0、job_id 空、task_kind ∈ {0,1,2,3} → 格码换全局格 → JobRecord（作业号 RMS-{Task_no}，优先级 = task_level，下单时间 = create_time）→ 作业库 Add → 条件回写 job_id；
/// 作业号由 Task_no 决定，Add 成功、回写失败的下一轮直接补回写（幂等，重启不重复入池；补上之前作业可能已派出，按“业务行还在”处理，不作废、不写进度）。task_kind 5 / 97～100 不进内核、指定车任务不入池，只告警。
/// ② 进度回写（按作业状态推出、不一致才写）：认领 → 1 + 车号；段 1 到起点 → 2；取货确认写成后 → 3；段 2 到终点 → 4；回池 → 0、清车号。
/// ③ 取放：段完成后经网关原地服务顶升 / 放下；做没做完只认本次认领那条指令的结果（任务号一致、taskResult = 0、托板到位），
/// 重启后先查指令台账，没有完成记录就转人工，不按车上有没有货推断；
/// 取货 → 起点货位回写 → ConfirmPickup（提交段 2），顶升后有货开关报无货则原地不动、在任务上提示（托板不放、不解绑），报有货后自动接着送；放货 → 终点货位 + 条码 + IO_CONTROL = 12 → 收尾（T_DEVICE_TASK 推进、UpdateVehicle、删行）→ ConfirmDropoff。
/// 先业务回写、后确认作业：崩在中间重启后作业仍在，按"放货指令已完成 + 行已删"补确认，不重复回写 WMS。
/// 发指令前核对车停在起点 / 终点，不在就不发、任务上提示，车回来了接着发；
/// 待人工的搬运作业停在当前步骤（rms_tasks.status：2 取货 / 3 载货去终点 / 4 放货），由人确认已完成、重做、解绑或重新绑车（ManualStepAsync）。
/// ④ 取消 / 改车：900 → CancelJob（作废后删行）；600 → CancelJob(改车)，回池后写回 0；行被删 = 取消；载货中拒绝并转人工。
/// 写业务库：每张单各写各的，写完一步才做下一步。不拿着锁等：没写完先放开锁去做别的单，写完马上从这一步接着做（WriteAsync、AgainAsync），一张单卡住不拖住别的单。读业务表、读指令记录也一样。
/// 回告 WMS“开始执行”单独在后台做（ReportStart），不占这张单的写入次序：没成功照常取货，隔几秒重试到成功为止。
/// ⑤ 充电作业：段到桩（请求完成）→ ConfirmChargingStarted；结束由充电策略按电量判（EndCharging），桥接不管
/// </summary>
public sealed class BusinessBridge
{
    /// <summary>业务作业号前缀（内核作业号 = 前缀 + rms_tasks.Task_no）</summary>
    public const string JobPrefix = "RMS-";

    private readonly SiteMap _map;
    private readonly CellCodeIndex _codes;
    private readonly IBusinessTaskPort _repo;
    private readonly IJobStore _jobs;
    private readonly DispatchCoordinator _coordinator;
    private readonly IMoveGateway _moves;
    private readonly Func<int, MoveKind, int, long, Task<VehicleServiceResult>> _service;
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
    private readonly FollowUps _later;                  // 在等库、有了结果要接着做的单
    private readonly Dictionary<string, (MoveKind Kind, Task<VehicleServiceResult> Task)> _svc = new(StringComparer.Ordinal);   // 在途原地服务（作业号#段 → 动作 + 结果；按段区分，取货的结果不会被当成放货）
    private readonly Dictionary<string, DateTime> _retryAt = new(StringComparer.Ordinal);                                        // 原地服务失败后的重试时刻（作业号#段）
    private readonly HashSet<string> _serviceDone = new(StringComparer.Ordinal);    // 本进程内已成功的原地服务（作业号#段），防止回写失败重试时重复顶升 / 放下
    private readonly Dictionary<string, TaskWait> _notAt = new(StringComparer.Ordinal);   // 该发取放货指令、车却不在起点 / 终点的作业 → 任务上的提示，每拍重算
    private readonly Dictionary<long, StartReport> _starts = new();               // 业务任务号 → 回告 WMS“开始执行”到哪了（本进程去重；跨重启由仓储 start_time 条件写入去重）
    private readonly Dictionary<string, string> _failed = new(StringComparer.Ordinal);   // 已写给 WMS 的待人工原因（作业号 → 原因），变了才再写
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _cancelledBy = new(StringComparer.Ordinal);   // 人工取消的作业 → 取消人，结束业务单时写进控制单历史
    private readonly Dictionary<string, DateTime> _warned = new(StringComparer.Ordinal);
    private readonly List<string> _events = new();
    private readonly Func<int, bool, Task>? _onGoodsChanged;
    private readonly IStationCheckPort? _stations;
    private Task _stationTask = Task.CompletedTask;
    private Task<(IReadOnlyList<BusinessTask> Rows, IReadOnlyList<OpenControl> Controls)>? _scan;   // 正在后台读的业务表
    private readonly Dictionary<long, int> _touched = new();                      // 业务任务号 → 本进程最近一次改它是第几次读表期间：读的时候改过的，以内存里的为准
    private int _scanNo;

    /// <summary>构造：依赖都由 StartKernel 的 Active 组装传入（网关原地服务、内核快照、执行器、作业库、移动网关）</summary>
    public BusinessBridge(SiteMap map, CellCodeIndex codes, IBusinessTaskPort repo, IJobStore jobs, DispatchCoordinator coordinator, IMoveGateway moves,
                          Func<int, MoveKind, int, long, Task<VehicleServiceResult>> service, Func<Task<IReadOnlyList<VehicleView>>> vehicles,
                          Func<int> nowTick, Func<DateTime> utcNow, BridgeOptions options, Action<string>? info = null, Action<string>? warn = null,
                          Func<int, bool, Task>? onGoodsChanged = null, IStationCheckPort? stations = null)
    {
        _map = map; _codes = codes; _repo = repo; _jobs = jobs; _coordinator = coordinator; _moves = moves;
        _service = service; _vehicles = vehicles; _nowTick = nowTick; _utcNow = utcNow; _opt = options;
        _info = info ?? (_ => { });
        _warn = warn ?? (_ => { });
        _onGoodsChanged = onGoodsChanged;
        _stations = stations;
        _later = new FollowUps(async body =>
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try { await body().ConfigureAwait(false); }
            finally { _gate.Release(); }
        }, ex => Warn("again", $"等库以后接着做时出错（下一轮重试）：{ex.GetBaseException().Message}"));
    }

    /// <summary>记下作业的取消人；null = 取消没成，清掉</summary>
    public void NoteCancelledBy(string jobId, string? cancelledBy)
    {
        if (cancelledBy is null) _cancelledBy.TryRemove(jobId, out _);
        else _cancelledBy[jobId] = cancelledBy;
    }

    /// <summary>人点了取消：先把业务行写成 900，之后再收车、作废作业，中途重启也会接着取消。job_id 还没写上的，按任务号找。返回没写成的原因，null = 写成了，或没有业务行（充电、移位作业）</summary>
    public async Task<string?> MarkCancelledAsync(string jobId)
    {
        if (!jobId.StartsWith(JobPrefix, StringComparison.Ordinal)) return null;
        try
        {
            while (true)
            {
                Task writing;
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!_scanned) return "刚启动，业务表还没读到，没有取消，请过一会儿再点";
                    if (RowOf(jobId) is not { Status: < 600 } r) return null;   // 业务行没了，或已写成取消
                    if (await WriteAsync(jobId, "取消标记", () => SaveProgressAsync(r.TaskNo, 900, r.RmsId), keep: true).ConfigureAwait(false)) { Remember(r with { Status = 900 }); return null; }
                    writing = PendingOf(r);
                }
                finally { _gate.Release(); }
                await writing.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Warn($"mark:{jobId}", $"作业 {jobId} 要取消，但业务行没有写成 900：{ex.GetBaseException().Message}");
            return $"没写进库，没有取消，请再点一次：{ex.GetBaseException().Message}";
        }
    }

    /// <summary>作业号 ↔ Task_no</summary>
    public static string JobIdOf(long taskNo) => JobPrefix + taskNo;

    /// <summary>最近的桥接事件（诊断 / 验收用，最多保留 2000 条）</summary>
    public IReadOnlyList<string> Events { get { lock (_events) return _events.ToList(); } }

    /// <summary>
    /// 桥接一拍（由宿主的桥接循环调用；上一拍没结束则本拍跳过，不重入）：到扫描间隔先整表扫描（入池 / 取消 / 改车 / 孤儿行），再跟进作业进度与原地取放
    /// </summary>
    public async Task TickAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            await PassAsync(await ScanAsync().ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>跟进一遍全部单子；scanned = 刚读到新的业务表</summary>
    private async Task PassAsync(bool scanned)
    {
        try
        {
            await ProgressAsync(scanned).ConfigureAwait(false);
            if (scanned && _stations is not null && _stationTask.IsCompleted) _stationTask = CheckStationsAsync(_stations);   // 后台读，设备慢不拖住取放货；没读完不开下一次
            await WriteRemarksAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Warn("tick", $"业务桥接本拍异常：{ex.GetBaseException().Message}");
        }
    }

    // ============================== 扫描：入池 / 取消 / 改车 ==============================

    // ---------- 每张单各写各的 ----------

    private readonly SemaphoreSlim _writers = new(16, 16);                         // 同时最多写几张单，不占满连接
    private readonly Dictionary<string, OrderWrites> _writes = new(StringComparer.Ordinal);
    /// <summary>一张单写到哪了：Now = 正在写的那一步；Done = 这一轮收尾里已经写完的步骤，中途再来不重复写</summary>
    private sealed class OrderWrites
    {
        public (string Step, bool Keep, Task Task)? Now;
        public readonly HashSet<string> Done = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// 写一张单的一步，写成返回 true。没写完返回 false：先跳过这张单，写完马上从头再看这张单（AgainAsync），走到这一步时就是写成的了；没写成的抛原来的错，下一轮重写。
    /// 同一张单一次只写一步，先后不会乱。keep = 几步连着做的，写完记着，整件事做完再由 Written 一起清；步骤名带认领版本，中途取消、任务号复用时不会当成已经写过
    /// </summary>
    private async Task<bool> WriteAsync(string order, string step, Func<Task> write, bool keep = false)
    {
        if (!_writes.TryGetValue(order, out var w)) _writes[order] = w = new OrderWrites();
        for (int i = 0; i < 2; i++)   // 先收上一次没等到的，再写这一步
        {
            if (w.Now is null)
            {
                if (w.Done.Contains(step)) return true;
                var task = StartAsync();
                w.Now = (step, keep, task);
                if (!task.IsCompleted) _later.Add(order, task, () => AgainAsync(order));
            }
            var now = w.Now.Value;
            if (!now.Task.IsCompleted) return false;
            w.Now = null;
            if (now.Task.IsCompletedSuccessfully && now.Keep) w.Done.Add(now.Step);
            if (now.Step != step) continue;   // 别的步骤没写成的，由那一步自己的流程重写
            if (w.Done.Count == 0) _writes.Remove(order);
            await now.Task.ConfigureAwait(false);
            return true;
        }
        return false;

        async Task StartAsync()
        {
            await _writers.WaitAsync().ConfigureAwait(false);
            try { await write().ConfigureAwait(false); }
            finally { _writers.Release(); }
        }
    }

    /// <summary>这张单等的写库、读指令记录有结果了：从头再看一遍，走到哪步做哪步</summary>
    private async Task AgainAsync(string order)
    {
        if (_coordinator.Stopping) return;
        if (long.TryParse(order.AsSpan(JobPrefix.Length), out long taskNo) && _rows.TryGetValue(taskNo, out var r)) await RowAsync(r).ConfigureAwait(false);
        if (_jobs.Get(order) is { } j && !_jobs.IsSaving(order)) await FollowOneAsync(j, VehicleNow()).ConfigureAwait(false);
        _coordinator.ForgetTasks(order);
    }

    /// <summary>处理一张单的一段：出错只告警、下一轮重试；指令记录还在读的先放下，读完马上再来</summary>
    private async Task OrderAsync(string order, string key, string failed, Func<Task> work)
    {
        try { await work().ConfigureAwait(false); }
        catch (NotReadYetException x) { if (!_later.Busy(order + "#读")) _later.Add(order + "#读", x.Read, () => AgainAsync(order)); }
        catch (Exception ex) { Warn(key, $"{failed}：{ex.GetBaseException().Message}"); }
    }

    /// <summary>这张单在等的那件事：正在写的一步，或正在回告的“开始执行”；写不成的会抛错。不能拿着锁等</summary>
    private Task PendingOf(BusinessTask r) =>
        _writes.TryGetValue(r.JobId ?? JobIdOf(r.TaskNo), out var w) && w.Now is { } now ? now.Task
            : _starts.TryGetValue(r.TaskNo, out var s) && s.Task is { } report ? Task.WhenAny(report) : Task.CompletedTask;

    /// <summary>停机：等在写的都有结果，不另设时限（SQL 有自己的限时），返回没写成的单。人工处理写完一步会接着写下一步，所以等到没有新的为止</summary>
    public async Task<IReadOnlyList<string>> DrainAsync()
    {
        var (seen, failed) = (new HashSet<Task>(), new List<string>());
        while (true)
        {
            List<(string What, Task Write)> left;
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                left = [.. _writes.Where(x => x.Value.Now is not null).Select(x => ($"{x.Key} 的“{x.Value.Now!.Value.Step}”", x.Value.Now!.Value.Task)),
                    .. _starts.Where(x => x.Value.Task is not null).Select(x => ($"{JobIdOf(x.Key)} 的“开始执行”", x.Value.Task!))];
            }
            finally { _gate.Release(); }
            left.RemoveAll(x => !seen.Add(x.Write));
            if (left.Count == 0) return failed;
            foreach (var (what, write) in left)
            {
                try { await write.ConfigureAwait(false); }
                catch { failed.Add(what); }
            }
        }
    }

    /// <summary>这张单几步连着做的都做完了</summary>
    private void Written(string order) { if (_writes.TryGetValue(order, out var w)) { w.Done.Clear(); if (w.Now is null) _writes.Remove(order); } }

    // ---------- 回告 WMS“开始执行” ----------

    private static readonly TimeSpan StartRetry = TimeSpan.FromSeconds(5);   // 回告没成功，隔多久再试
    private readonly SemaphoreSlim _starters = new(4, 4);                    // 同时最多几张单在回告；和写库名额分开，WMS 不通也不占写库的

    /// <summary>一张单的回告：Task = 正在回告的那一次；Done = 不用再回告了</summary>
    private sealed class StartReport { public Task? Task; public DateTime RetryAt; public bool Done; }

    /// <summary>回告 WMS“开始执行”，不等结果，不影响取货；没成功的隔几秒再试。每次跟进时调用，同一张单同时只有一次在途</summary>
    private void ReportStart(BusinessTask r)
    {
        if (!_starts.TryGetValue(r.TaskNo, out var s)) _starts[r.TaskNo] = s = new StartReport();
        if (s.Task is { IsCompleted: true } t)
        {
            s.Task = null;
            if (t.IsCompletedSuccessfully) s.Done = true;
            else
            {
                s.RetryAt = _utcNow() + StartRetry;
                Warn($"start:{r.TaskNo}", $"rms_tasks {r.TaskNo} 回告 WMS“开始执行”没成功，照常取货，后台接着重试：{t.Exception?.GetBaseException().Message ?? "已取消"}");
            }
        }
        if (s.Done || s.Task is not null || _utcNow() < s.RetryAt || !_starters.Wait(0)) return;
        s.Task = Task.Run(async () =>
        {
            try { await _repo.StartedAsync(r).ConfigureAwait(false); }
            finally { _starters.Release(); }
        });
    }

    /// <summary>放货、取消要回写 WMS 了：不再回告“开始执行”。正在回告的要等它完，不然“开始执行”晚到，会把 WMS 上的“已送到”改回去。返回能不能往下写</summary>
    private bool StopStart(BusinessTask r)
    {
        if (!_starts.TryGetValue(r.TaskNo, out var s)) _starts[r.TaskNo] = s = new StartReport();
        s.Done = true;
        return s.Task is null or { IsCompleted: true };
    }

    // ---------- 读表 ----------

    /// <summary>
    /// 到扫描间隔就在后台整表读 rms_tasks 和 WMS 控制单（被别的写锁住、库慢都不拖住取放货），读完马上处理：未入池的建作业、回写作业号；
    /// 已入池的处理 900 / 600 与作业库对不上的情况。返回这一拍有没有新读到的
    /// </summary>
    private async Task<bool> ScanAsync()
    {
        var utc = _utcNow();
        if (_scan is null && (!_scanned || (utc - _lastScan).TotalMilliseconds >= _opt.ScanMs))
        {
            _lastScan = utc;
            _scanNo++;
            _scan = ReadAsync();
            if (!_scan.IsCompleted) _later.Add("读业务表", _scan, async () => { if (!_coordinator.Stopping && await TakeScanAsync().ConfigureAwait(false)) await PassAsync(true).ConfigureAwait(false); });
        }
        return await TakeScanAsync().ConfigureAwait(false);

        async Task<(IReadOnlyList<BusinessTask>, IReadOnlyList<OpenControl>)> ReadAsync() => (await _repo.ScanAsync().ConfigureAwait(false), await _repo.OpenControlsAsync().ConfigureAwait(false));
    }

    /// <summary>读完了的业务表拿来处理；没有读完的返回 false</summary>
    private async Task<bool> TakeScanAsync()
    {
        if (_scan is not { IsCompleted: true } scan) return false;
        _scan = null;
        try { await ApplyAsync(await scan.ConfigureAwait(false)).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Warn("scan", $"读业务表失败（下一轮重试）：{ex.GetBaseException().Message}");
            ForgetStations();
            return false;
        }
        return _scanned = true;
    }

    private async Task ApplyAsync((IReadOnlyList<BusinessTask> Rows, IReadOnlyList<OpenControl> Controls) read)
    {
        // 读的这一会儿自己改过、删掉的行，读到的可能是旧的：以内存里的为准，下次再读
        var mine = _rows;
        _rows = read.Rows.GroupBy(r => r.TaskNo).Where(g => _touched.GetValueOrDefault(g.Key) < _scanNo).ToDictionary(g => g.Key, g => g.First());
        foreach (var (no, r) in mine) if (_touched.GetValueOrDefault(no) >= _scanNo) _rows[no] = r;
        foreach (long no in _touched.Where(x => x.Value < _scanNo).Select(x => x.Key).ToList()) _touched.Remove(no);
        foreach (long no in _starts.Keys.Where(no => !_rows.ContainsKey(no)).ToList()) _starts.Remove(no);   // 业务行没了：不再回告，任务号再用时重新回告
        _byJob = _rows.Values.Where(r => r.JobId != null).GroupBy(r => r.JobId!).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        UpdatePlanned(read.Controls);

        foreach (var r in _rows.Values.ToList())
        {
            await RowAsync(r).ConfigureAwait(false);
            _coordinator.ForgetTasks(r.JobId ?? JobIdOf(r.TaskNo));
        }
    }

    /// <summary>处理一行：已入池的看取消、改车、改终点；没入池的建作业，再回写 job_id</summary>
    private Task RowAsync(BusinessTask r) => OrderAsync(r.JobId ?? JobIdOf(r.TaskNo), $"row:{r.TaskNo}", $"rms_tasks {r.TaskNo} 处理失败（下一轮重试）", async () =>
    {
        if (r.JobId is not null) { if (!await EndPendingAsync(r).ConfigureAwait(false)) await BoundRowAsync(r).ConfigureAwait(false); }
        else if (await PrepareIntakeAsync(r).ConfigureAwait(false) is { } jobId) await BindAsync(r, jobId).ConfigureAwait(false);
    });

    /// <summary>作业已建好的行，回写 job_id</summary>
    private async Task BindAsync(BusinessTask r, string jobId)
    {
        try
        {
            if (!await WriteAsync(jobId, "作业号", async () =>
            {
                // 没写上：行刚被删，或这次没更新到。不在这里下结论，下一轮整表扫描再定（行还在就补绑，行没了按已删除作废）
                if (!await _repo.BindJobAsync(r.TaskNo, jobId).ConfigureAwait(false)) throw new InvalidOperationException("没有更新到这一行");
            }).ConfigureAwait(false)) return;
            Remember(r with { JobId = jobId });
            Event($"入池 {jobId}：{r.StartCell} → {r.EndCell}，优先级 {r.Level}");
        }
        catch (Exception ex)
        {
            Warn($"bind:{r.TaskNo}", $"rms_tasks {r.TaskNo} 的 job_id 没有写上（作业 {jobId} 已建），下一轮扫描后重试：{ex.GetBaseException().Message}");
        }
    }

    /// <summary>
    /// 把还没做完的出入库单交给派车执行器排先后：WMS 控制单（货可能还在输送线上）加上四向车任务。
    /// 只看四向车任务会漏：外侧的货常比里侧先变成四向车任务，那时里侧的单还只在 IO_CONTROL 里
    /// </summary>
    private void UpdatePlanned(IReadOnlyList<OpenControl> controls)
    {
        var rows = _rows.Values.Where(r => !r.Ended).ToList();
        bool Picked(BusinessTask r) => r.Status is 3 or 4 || r.JobId is { } id && _jobs.Get(id) is { Segment: 2 };   // 已取走：起点不再算待出库。进度 3 比作业晚一拍，所以也看作业
        var picked = rows.Where(Picked).Select(r => r.RelativeTaskNo).ToHashSet();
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
            if (!Picked(r)) Add(outgoing, r.StartCell, r.Barcode);
        }
        _coordinator.SetPlanned(incoming, outgoing);
    }

    /// <summary>现读各任务要用的站台能不能取放货，交给派车执行器放行：没取货的查起点（派了车也接着查，进口之前还要核对），没放完的查终点</summary>
    private async Task CheckStationsAsync(IStationCheckPort stations)
    {
        try
        {
            long stamp = _coordinator.StationStamp;
            var items = new Dictionary<StationCheckRequest, (string JobId, bool Drop)>();
            foreach (var r in _rows.Values.Where(r => r.JobId is not null && !r.Ended))
            {
                if (_jobs.Get(r.JobId!) is not { Status: not (JobStatus.Completed or JobStatus.Cancelled) } j) continue;
                if (j.Segment == 1 && PortGate.IsPort(_map, j.Pickup.CellIdx)) items[new(r.TaskNo, r.StartCell, false)] = (j.JobId, false);
                if (PortGate.IsPort(_map, j.Dropoff.CellIdx)) items[new(r.TaskNo, r.EndCell, true)] = (j.JobId, true);
            }
            var results = items.Count == 0 ? new Dictionary<StationCheckRequest, StationResult>() : await stations.CheckAsync(items.Keys.ToList()).ConfigureAwait(false);
            foreach (var x in results.Where(x => x.Value.State == StationState.Unreadable).DistinctBy(x => x.Key.CellCode))
                Warn($"station:{x.Key.CellCode}", $"站台 {x.Key.CellCode} 检测不了，先不放行：{x.Value.Detail}");
            _coordinator.SetStations(results.ToDictionary(x => items[x.Key], x => x.Value.State), stamp);
        }
        catch (Exception ex) { Warn("stations", $"站台检测失败，先不放行：{ex.GetBaseException().Message}"); ForgetStations(); }
    }

    /// <summary>站台没检测成：以前的结果全部作废，还没进层间线的车先不放</summary>
    private void ForgetStations() => _coordinator.SetStations(new Dictionary<(string JobId, bool Drop), StationState>(), 0);

    /// <summary>等待原因写进 rms_tasks.remark：只存代码和参数，文字由前端按语言翻译；原因变了才写，不等了写回 "-"</summary>
    private async Task WriteRemarksAsync()
    {
        var waits = _coordinator.WaitsSnapshot();
        var changed = new List<(BusinessTask Row, string Remark)>();
        foreach (var r in _rows.Values.Where(r => r.JobId != null))
        {
            string want = _notAt.TryGetValue(r.JobId!, out var w) || waits.TryGetValue(r.JobId!, out w) ? RemarkOf(w) : "-";
            if (want != r.Remark && (want != "-" || r.Remark?.StartsWith('{') == true)) changed.Add((r, want));
        }
        foreach (var (r, remark) in changed)
        {
            try { if (await WriteAsync(r.JobId!, "备注 " + remark, () => _repo.UpdateRemarksAsync([(r.TaskNo, remark)])).ConfigureAwait(false)) Remember(r with { Remark = remark }); }
            catch (Exception ex) { Warn($"remark:{r.TaskNo}", $"rms_tasks {r.TaskNo} 等待原因没写上（下一轮重试）：{ex.GetBaseException().Message}"); }
        }
    }

    private string RemarkOf(TaskWait w) => System.Text.Json.JsonSerializer.Serialize(
        new { code = w.Code, cell = w.Cell is int c ? _codes.CodeOf(c) : null, barcode = w.Barcode, rmsId = w.RmsId, since = w.IsPort ? w.Since?.ToString("MM-dd HH:mm") : null },
        new System.Text.Json.JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

    /// <summary>人工改终点：货位要空着、没分配给别人；还没开始送的任务才能改。改完由派车执行器按新终点重新判断能不能放</summary>
    public async Task<(bool Done, string Message)> ChangeEndAsync(string jobId, string? cellCode)
    {
        string from, code = cellCode?.Trim() ?? "";
        int cell;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_jobs.Get(jobId) is not { Kind: IntentKind.Transport } j || !_byJob.TryGetValue(jobId, out var r)) return (false, "作业不存在，或业务单已删除");
            from = r.EndCell ?? "";
            if (r.Status >= 600) return (false, "业务单已要求取消或改车，不能改终点");
            if (j.Status is not (JobStatus.New or JobStatus.ManualRequired) && !_coordinator.IsHolding(jobId)) return (false, "作业正在执行，不能改终点");
            if (!_codes.TryGetCell(code, out cell)) return (false, $"货位 {code} 不存在");
            if (await _coordinator.RejectNewDropoffAsync(j, cell).ConfigureAwait(false) is { } bad) return (false, $"不能改到 {code}：{bad}");
        }
        finally { _gate.Release(); }
        // 先改作业，写成后再改业务单；等写库时不占着锁
        if (await _coordinator.ChangeDropoffAsync(jobId, new PoseGoal(_map.LayerOf(cell), cell), _nowTick()).ConfigureAwait(false) is { } no) return (false, no);
        try
        {
            while (true)
            {
                Task writing;
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!_byJob.TryGetValue(jobId, out var r) || !await EndPendingAsync(r).ConfigureAwait(false)) return (true, $"作业 {jobId} 的终点已从 {from} 改为 {code}");
                    writing = PendingOf(r);
                }
                finally { _gate.Release(); }
                await writing.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Warn($"end:{jobId}", $"作业 {jobId} 的终点已改为 {code}，业务单还没写成，后台接着写：{ex.GetBaseException().Message}");
            return (true, $"作业 {jobId} 的终点已改为 {code}，业务单没写进库，后台接着重写，写成前不放货，不要重复点");
        }
    }

    /// <summary>
    /// 业务单的终点和作业不一样（人工改了终点，业务单还没跟着改，重启前没写完的也算）：写成作业的终点。车按作业去放货、记账按业务单，所以以作业为准。
    /// 返回 true = 还没写完，这张单先不往下做；没写成就抛错，下一轮重写，写成为止
    /// </summary>
    private async Task<bool> EndPendingAsync(BusinessTask r)
    {
        if (r.Status >= 600 || _jobs.Get(r.JobId!) is not { Status: not (JobStatus.Completed or JobStatus.Cancelled) } j) return false;
        if (_codes.TryGetCell(r.EndCell ?? "", out int end) && end == j.Dropoff.CellIdx || _codes.CodeOf(j.Dropoff.CellIdx) is not { } code) return false;
        if (!await WriteAsync(r.JobId!, "终点 " + code, () => _repo.ChangeEndAsync(r, code)).ConfigureAwait(false)) return true;
        Remember(r with { EndCell = code });
        Event($"改终点 {r.JobId}：业务单 {r.EndCell} → {code}");
        return false;
    }

    /// <summary>校验未入池行并在作业库建作业，返回待批量回写 rms_tasks.job_id 的作业号（不合格返回 null）；作业已建、上次没绑上的直接补绑</summary>
    private async Task<string?> PrepareIntakeAsync(BusinessTask r)
    {
        string jobId = JobIdOf(r.TaskNo);
        // 作业已建但 job_id 没写上：不再看业务状态，先补绑（期间作业可能已派出，业务也可能已取消 / 改车，绑上后按已入池的行处理）
        bool open = _jobs.Get(jobId) is { Status: not (JobStatus.Completed or JobStatus.Cancelled) }, same = SameOrder(jobId, r);
        if (open && same) return jobId;
        if (r.Ended)   // 还没入池就取消或人工完成：没有作业要收，直接删行
        {
            string? by = _cancelledBy.GetValueOrDefault(jobId);
            if (!await WriteAsync(jobId, "取消", () => _repo.CancelledAsync(r, by)).ConfigureAwait(false)) return null;
            NoteCancelledBy(jobId, null);
            Forget(r);
            Event($"取消 rms_tasks {r.TaskNo}：还没入池，业务行已删除");
            return null;
        }
        if (open)   // 任务号会循环使用：同号的上一张单还没结束（业务行已删），不能绑到它上面，不然会按旧的起终点走
        {
            Warn($"same:{r.TaskNo}", $"rms_tasks {r.TaskNo} 先不入内核：同号的上一张单 {jobId} 还没结束，请先处理它，结束后这张单自动入内核");
            return null;
        }
        if (r.TaskKind is not (0 or 1 or 2 or 3))
        {
            if (r.Status < 600)
                Warn($"kind:{r.TaskNo}", $"rms_tasks {r.TaskNo} task_kind = {r.TaskKind}（换层 / 充电 / 避让）Active 下不进内核，已忽略；内核自己决定换层、充电、避让");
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
        if (!TryCells(r, out int from, out int to))
        {
            Warn($"cell:{r.TaskNo}", $"rms_tasks {r.TaskNo} 起点 {r.StartCell} 或终点 {r.EndCell} 不在已发布地图上，不入内核");
            return null;
        }
        // 任务号会循环使用：同号的旧作业已结束，下单时间对不上就是新单，重建作业；对得上的是同一单（没绑上就结束了），补绑后按已结束处理
        return same || await AddJobAsync(NewJob(jobId, r, from, to)).ConfigureAwait(false) ? jobId : null;
    }

    /// <summary>内核里这个号的作业是不是这张业务单建的：下单时间（作业库只存到毫秒）和起点都一样。业务单没写下单时间的，作业还没结束就算是</summary>
    private bool SameOrder(string jobId, BusinessTask r) => _jobs.Get(jobId) is { } j && (OrderTimeOf(r) is not { } at ? !JobRules.IsFinished(j.Status)
        : Math.Abs((at - j.OrderTimeUtc).TotalMilliseconds) <= 1 && _codes.TryGetCell(r.StartCell ?? "", out int from) && from == j.Pickup.CellIdx);

    /// <summary>业务单的下单时间，按本地时间转 UTC</summary>
    private static DateTime? OrderTimeOf(BusinessTask r) =>
        r.CreateTime is not DateTime ct ? null : ct.Kind == DateTimeKind.Utc ? ct : DateTime.SpecifyKind(ct, DateTimeKind.Local).ToUniversalTime();

    /// <summary>建作业，写成返回 true；没写完的写完马上再来</summary>
    private Task<bool> AddJobAsync(JobRecord job) => WriteAsync(job.JobId, $"建作业 {job.OrderTimeUtc.Ticks}", () => _jobs.AddAsync(job));

    /// <summary>起点、终点格码换成全局格；有一个不在已发布地图上就是 false</summary>
    private bool TryCells(BusinessTask r, out int from, out int to)
    {
        to = -1;
        return _codes.TryGetCell(r.StartCell ?? "", out from) && _codes.TryGetCell(r.EndCell ?? "", out to);
    }

    /// <summary>由业务行建内核作业（段 1 未载货可安全中止，允许死锁级 3 自动撤销回池）</summary>
    private JobRecord NewJob(string jobId, BusinessTask r, int from, int to) => new()
    {
        JobId = jobId,
        Kind = IntentKind.Transport,
        Pickup = new PoseGoal(_map.LayerOf(from), from),
        Dropoff = new PoseGoal(_map.LayerOf(to), to),
        Priority = r.Level,
        OrderTimeUtc = OrderTimeOf(r) ?? _utcNow(),
        Abortable = true,
    };

    /// <summary>已入池的业务行：处理取消（900）/ 人工完成（901）/ 改车（600），以及作业库里查不到或已作废的作业</summary>
    private async Task BoundRowAsync(BusinessTask r)
    {
        var j = _jobs.Get(r.JobId!);
        int now = _nowTick();
        if (r.Ended || j?.Status == JobStatus.Cancelled)
        {
            var res = j is null || j.Status == JobStatus.Cancelled ? null : await _coordinator.CancelJobAsync(r.JobId!, now, false, $"业务取消（rms_tasks {r.TaskNo} status = {r.Status}）", byHand: r.Status == 900).ConfigureAwait(false);
            j = _jobs.Get(r.JobId!);
            if (j is null || j.Status == JobStatus.Cancelled)
            {
                if (!StopStart(r)) return;   // 正在回告“开始执行”：两边各锁着业务行、控制单互相等，等它完了下一轮再取消
                string? by = _cancelledBy.GetValueOrDefault(r.JobId!);
                if (!await WriteAsync(r.JobId!, "取消", () => _repo.CancelledAsync(r, by)).ConfigureAwait(false)) return;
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
            // 作业库里没有（如作业行被清）：待选车的重新入池（同号作业已结束的整行覆盖），其余只告警
            if (r.Status == 0 && TryCells(r, out int from, out int to))
            {
                if (await AddJobAsync(NewJob(r.JobId!, r, from, to)).ConfigureAwait(false)) Event($"重新入池 {r.JobId}（作业库里没有该作业）");
            }
            else Warn($"nojob:{r.TaskNo}", $"rms_tasks {r.TaskNo} 已关联作业 {r.JobId}，但作业库里没有该作业（status {r.Status}），请人工处理");
            return;
        }
        // 还没派出时业务改了优先级：按新的排队（已派出的不变）
        if (j.Status == JobStatus.New && j.Priority != r.Level && !_jobs.IsSaving(j.JobId))
            await WriteAsync(j.JobId, $"优先级 {r.Level}", async () =>
            {
                if (await _jobs.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.New, JobStatus.New, now, x => x.Priority = r.Level).ConfigureAwait(false)) Event($"改优先级 {j.JobId}：{j.Priority} → {r.Level}");
            }).ConfigureAwait(false);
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
                if (!await WriteAsync(r.JobId!, "进度 0/0", () => SaveProgressAsync(r.TaskNo, 0, 0)).ConfigureAwait(false)) return;
                Remember(r with { Status = 0, RmsId = 0 });
                Event($"改车 {r.JobId}：已关闭认领回池，重新选车");
            }
        }
    }

    /// <summary>业务行已写成取消 / 改车就不再往下跟进：货在车上的转人工，不能让车载着货停在那没人管</summary>
    private Task HoldLoadedAsync(JobRecord j, string why) =>
        j.Segment == 2 && j.Status != JobStatus.ManualRequired ? _coordinator.HoldForManualAsync(j.JobId, _nowTick(), why) : Task.CompletedTask;

    // ============================== 进度：回写 / 原地取放 / 确认 ==============================

    /// <summary>搬运业务单建的作业（充电、移位等内核自己的作业不算）</summary>
    private static bool IsBusiness(JobRecord j) => j.Kind != IntentKind.Charging && j.JobId.StartsWith(JobPrefix, StringComparison.Ordinal);

    /// <summary>这一段的移动请求已完成（车到位）</summary>
    private async Task<bool> ArrivedAsync(JobRecord j) =>
        j.RequestId is not null && await _moves.QueryRequestAsync(j.RequestId).ConfigureAwait(false) == RequestState.Completed;

    /// <summary>本次认领发过的取货 / 放货指令，新的在前</summary>
    private async Task<List<DeviceTask>> ServiceTasksAsync(JobRecord j, DeviceTaskKind kind) =>
        (await _coordinator.TasksAsync(j.JobId).ConfigureAwait(false)).Where(t => t.IsServiceOf(kind, j.ClaimVersion)).ToList();

    /// <summary>跟进全部活动作业：先作废业务行已删的待派作业，再把变化的进度写回，最后逐条确认到桩、回告开始、做取放</summary>
    private async Task ProgressAsync(bool scanned)
    {
        var vehicleAsync = VehicleNow();
        var jobs = _jobs.All().Where(j => !_jobs.IsSaving(j.JobId)).ToList();   // 还在写库的，状态马上要变：先不回写进度、不往下做
        _notAt.Clear();
        if (scanned) await CancelOrphansAsync(jobs).ConfigureAwait(false);
        foreach (var j in jobs.Where(x => x.Status == JobStatus.New || JobRules.IsActive(x.Status)))
        {
            await FollowOneAsync(j, vehicleAsync).ConfigureAwait(false);
            _coordinator.ForgetTasks(j.JobId);
        }
    }

    /// <summary>这一遍里用的车况，用到才取，只取一次</summary>
    private Func<int, Task<VehicleView?>> VehicleNow()
    {
        IReadOnlyList<VehicleView>? vs = null;
        return async rms => (vs ??= await _vehicles().ConfigureAwait(false)).FirstOrDefault(v => v.RmsId == rms);
    }

    /// <summary>跟进一张单：先回写进度，再往下做；进度没写完、没写成不影响取放货</summary>
    private async Task FollowOneAsync(JobRecord j, Func<int, Task<VehicleView?>> vehicleAsync)
    {
        _notAt.Remove(j.JobId);
        bool arrived = IsBusiness(j) && await ArrivedAsync(j).ConfigureAwait(false);
        if (IsBusiness(j)) await OrderAsync(j.JobId, $"progress:{j.JobId}", $"作业 {j.JobId} 进度回写失败（下一轮重试）", () => WriteProgressAsync(j, arrived)).ConfigureAwait(false);
        if (JobRules.IsActive(j.Status)) await OrderAsync(j.JobId, $"job:{j.JobId}", $"作业 {j.JobId} 桥接处理失败（下一轮重试）", () => FollowAsync(j, arrived, vehicleAsync)).ConfigureAwait(false);
    }

    /// <summary>刚整表扫描过：业务行已删除、仍在池中未认领（New）的业务作业直接作废，免得先派给车再撤销</summary>
    private async Task CancelOrphansAsync(IReadOnlyList<JobRecord> jobs)
    {
        foreach (var j in jobs.Where(x => x.Status == JobStatus.New && IsBusiness(x) && !HasRow(x.JobId)).ToList())
            await OrderAsync(j.JobId, $"orphan-new:{j.JobId}", $"作废孤儿作业 {j.JobId} 失败（下一轮重试）", async () =>
            {
                var res = await _coordinator.CancelJobAsync(j.JobId, _nowTick(), false, "业务行已删除（未认领）").ConfigureAwait(false);
                Event($"作废孤儿作业 {j.JobId}：业务行已删除，{res.Reason}");
            }).ConfigureAwait(false);
    }

    /// <summary>写业务行的进度和车号；没改到就抛错，内存里不当成已写，下一轮扫描读到新的状态再定</summary>
    private async Task SaveProgressAsync(long taskNo, int status, int rms)
    {
        if (!await _repo.UpdateProgressAsync(taskNo, status, rms).ConfigureAwait(false)) throw new InvalidOperationException("业务行已删除，或刚被取消、人工完成");
    }

    /// <summary>变化的进度回写 rms_tasks；已回池（New）的作业把业务行的状态和车号清回 0。arrived = 车已到位</summary>
    private async Task WriteProgressAsync(JobRecord j, bool arrived)
    {
        if (!_byJob.TryGetValue(j.JobId, out var r) || r.Status >= 600) return;
        int? want = j.Status switch
        {
            JobStatus.New => 0,
            JobStatus.Claimed or JobStatus.Queued => 1,
            JobStatus.Dispatched => arrived ? 2 : 1,
            JobStatus.PickedUp => arrived ? 4 : 3,
            JobStatus.ManualRequired when j.ClaimedBy is null => r.Status,   // 已与车解绑：只清车号，人工才能完成指令组
            _ => null,
        };
        int rms = want == 0 ? 0 : j.ClaimedBy ?? 0;
        if (want is int w && (w != r.Status || r.RmsId != rms)
            && await WriteAsync(j.JobId, $"进度 {w}/{rms}", () => SaveProgressAsync(r.TaskNo, w, rms)).ConfigureAwait(false)) Remember(r with { Status = w, RmsId = rms });
    }

    /// <summary>跟进一个活动作业：充电到桩确认、业务行没了按孤儿处理、回告开始执行（后台）、待人工原因写给 WMS、到位后取放</summary>
    private async Task FollowAsync(JobRecord j, bool arrived, Func<int, Task<VehicleView?>> vehicleAsync)
    {
        if (j.Kind == IntentKind.Charging)
        {
            if (j.Status != JobStatus.Dispatched || !await ArrivedAsync(j).ConfigureAwait(false)) return;
            await _coordinator.ConfirmChargingStartedAsync(j.JobId, _nowTick()).ConfigureAwait(false);
            Event($"充电到桩 {j.JobId}：车 {j.ClaimedBy}（{j.ChargerCode}）");
            return;
        }
        if (!IsBusiness(j)) return;
        if (!_byJob.TryGetValue(j.JobId, out var r))
        {
            if (_scanned && !HasRow(j.JobId)) await OrphanAsync(j, vehicleAsync).ConfigureAwait(false);   // 行还在、job_id 没写上的等补绑后再跟进
            return;
        }
        if (await EndPendingAsync(r).ConfigureAwait(false)) return;   // 改终点还没写完：先不往下做
        r = _byJob[j.JobId];
        // 业务已要求取消 / 改车：不再往下做。取货指令已经发出去的要先收完，否则取消一直被拒、车一直卡在起点
        if (r.Status >= 600)
        {
            if (j is not { Status: JobStatus.Dispatched, Segment: 1 } || (await ServiceTasksAsync(j, DeviceTaskKind.PickUp).ConfigureAwait(false)).Count == 0) return;
            arrived = true;   // 取货指令发出前车已到起点
        }
        int rms = j.ClaimedBy ?? 0;
        if (r.Status < 600 && (j.Status == JobStatus.Dispatched || j.Segment == 2 || _starts.ContainsKey(r.TaskNo))) ReportStart(r);
        string fail = j.Status == JobStatus.ManualRequired ? ManualText(j, r) : "";
        if (_failed.GetValueOrDefault(j.JobId, "") != fail)
        {
            if (!await WriteAsync(j.JobId, "原因 " + fail, () => _repo.FailedAsync(r, fail)).ConfigureAwait(false)) return;
            _failed[j.JobId] = fail;
        }
        if (j is { Status: JobStatus.ManualRequired, Segment: 1 } && await vehicleAsync(rms).ConfigureAwait(false) is { IdleConfirmed: true, Carrying: true } pv
            && pv.LastConfirmed.CellIdx == j.Pickup.CellIdx
            && (await ServiceTasksAsync(j, DeviceTaskKind.PickUp).ConfigureAwait(false)).Any(t => t.Status == DeviceTaskStatus.Completed))
            await FinishPickupAsync(j, r, rms).ConfigureAwait(false);   // 取货指令做完了、只是当时开关报无货：现在报有货，接着送
        else if (j.Status == JobStatus.ManualRequired)
            Warn($"manual:{j.JobId}", $"作业 {j.JobId}（rms_tasks {r.TaskNo}）{fail}");
        else if (j.Status == JobStatus.Dispatched && j.Segment == 1 && arrived)
            await ServeAsync(j, r, MoveKind.PickUp, await vehicleAsync(rms).ConfigureAwait(false)).ConfigureAwait(false);
        else if (j.Status == JobStatus.PickedUp && arrived && !_coordinator.IsHolding(j.JobId))   // 刚改去空货位等的不放
            await ServeAsync(j, r, MoveKind.DropOff, await vehicleAsync(rms).ConfigureAwait(false)).ConfigureAwait(false);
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

    /// <summary>车到位后顶升 / 放下，指令做完再往下收尾；收尾失败下一轮只重做收尾，不重复顶升 / 放下</summary>
    private async Task ServeAsync(JobRecord j, BusinessTask r, MoveKind kind, VehicleView? v)
    {
        int rms = j.ClaimedBy!.Value;
        string key = ServiceKey(j);
        if (!_serviceDone.Contains(key))
        {
            var res = await ServiceAsync(key, j, kind, v).ConfigureAwait(false);
            if (res is null || await ServiceFailedAsync(key, j, kind == MoveKind.PickUp ? "取货（顶升）" : "放货（放下）", res).ConfigureAwait(false)) return;
            if (kind == MoveKind.PickUp && res.Empty)   // 有货开关报无货不算取到：车和托板都不动，停在这一步；报有货后由 FollowAsync 接着往下走
            {
                await _coordinator.HoldForManualAsync(j.JobId, _nowTick(), "取完货，车的有货开关报无货", alarm: false).ConfigureAwait(false);
                return;
            }
            _serviceDone.Add(key);
        }
        if (await (kind == MoveKind.PickUp ? FinishPickupAsync(j, r, rms) : FinishDropoffAsync(j, r, rms)).ConfigureAwait(false)) _serviceDone.Remove(key);
    }

    /// <summary>货位的有货状态变了，告诉内核（站台、通道口不算货位）</summary>
    private async Task GoodsChangedAsync(string? code, bool hasGoods)
    {
        if (_onGoodsChanged != null && _codes.TryGetCell(code ?? "", out int cell) && _map.Cells[cell].Type == CellType.Cell)
            await _onGoodsChanged(cell, hasGoods).ConfigureAwait(false);
    }

    /// <summary>取货已完成（指令完成，或人工确认）：起点货位回写 → ConfirmPickup 提交段 2。进度 3 不在这里写，等作业写成已取货后由 WriteProgressAsync 写，免得没写成又退回 2。返回做完没有，没有 = 还在写库，写完从没写完的那步接着做</summary>
    private async Task<bool> FinishPickupAsync(JobRecord j, BusinessTask r, int rms)
    {
        if (!await WriteAsync(j.JobId, $"取货#{j.ClaimVersion}", () => _repo.PickedUpAsync(r), keep: true).ConfigureAwait(false)) return false;
        await GoodsChangedAsync(r.StartCell, false).ConfigureAwait(false);
        if (!await WriteAsync(j.JobId, $"确认取货#{j.ClaimVersion}", async () =>
        {
            var o = await _coordinator.ConfirmPickupAsync(j.JobId, _nowTick()).ConfigureAwait(false);   // 写库有结果才返回
            if (o.Status == SubmitStatus.Rejected && _jobs.Get(j.JobId) is { Segment: 1 }) throw new InvalidOperationException("取货确认：" + o.Reason);   // 作业没改成已取货：下一拍只重做这一步
            Event($"取货完成 {j.JobId}：车 {rms} 在 {r.StartCell}，段 2 {o.Status}{(o.Status == SubmitStatus.Rejected ? "：" + o.Reason : "")}");
        }).ConfigureAwait(false)) return false;
        Written(j.JobId);
        return true;
    }

    /// <summary>放货已完成（指令完成，或人工确认）：终点货位 + IO_CONTROL = 12 → 收尾删行 → ConfirmDropoff。每步写成了就不再重复通知 WMS；返回同上</summary>
    private async Task<bool> FinishDropoffAsync(JobRecord j, BusinessTask r, int rms)
    {
        if (!StopStart(r)) return false;
        if (!await WriteAsync(j.JobId, $"放货#{j.ClaimVersion}", () => _repo.DroppedAsync(r), keep: true).ConfigureAwait(false)) return false;
        await GoodsChangedAsync(r.EndCell, true).ConfigureAwait(false);
        if (!await WriteAsync(j.JobId, $"收尾#{j.ClaimVersion}", () => _repo.FinishAsync(r, rms), keep: true).ConfigureAwait(false)) return false;
        Forget(r);
        Written(j.JobId);
        await _coordinator.ConfirmDropoffAsync(j.JobId, _nowTick()).ConfigureAwait(false);
        Event($"放货完成 {j.JobId}：车 {rms} 在 {r.EndCell}，业务已回写（IO_CONTROL = 12、T_DEVICE_TASK 推进、删行）");
        return true;
    }

    /// <summary>
    /// 业务行已不在的活动作业：放货指令已完成（收尾后、确认前中断）→ 补 ConfirmDropoff；未取货的 → 取消（行被删 = 业务取消）；其余载货中的只告警，人工确认解绑后作废
    /// </summary>
    private async Task OrphanAsync(JobRecord j, Func<int, Task<VehicleView?>> vehicleAsync)
    {
        int now = _nowTick();
        bool loadedSeg = j.Status == JobStatus.PickedUp || j.Segment == 2;
        if (loadedSeg && !(j.Status == JobStatus.ManualRequired && j.ClaimedBy is null))
        {
            var v = j.ClaimedBy is int rms ? await vehicleAsync(rms).ConfigureAwait(false) : null;
            bool put = (await ServiceTasksAsync(j, DeviceTaskKind.DropOff).ConfigureAwait(false)).Any(t => t.Status == DeviceTaskStatus.Completed);
            if (put && v is not { IdleConfirmed: true }) return;   // 已经放完，只是车还没报空闲（刚重启）：等它报上来再收尾，不报人工
            if (put && v is { Carrying: false })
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
    /// 原地服务一步（键 = 作业号#段#认领版本）：没在途就发起并返回 null；在途未完成返回 null；完成返回结果（没发出去的记重试时刻，到点前不再发起）
    /// 发起前先查台账：本次认领已经发过这条指令（重启前发的）就按它的结果算，不重发；
    /// 再核对车没有故障、不在手动，就停在起点 / 终点；不行就不发，任务上提示，好了、回来了自动接着发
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
        var sent = (await ServiceTasksAsync(j, kind == MoveKind.PickUp ? DeviceTaskKind.PickUp : DeviceTaskKind.DropOff).ConfigureAwait(false)).FirstOrDefault();
        if (sent is { Status: DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted }) return null;   // 执行器还在和车对账
        if (sent is not null && sent.Status != DeviceTaskStatus.Completed) return new VehicleServiceResult(false, "指令已下发，但没有完成记录", NeedManual: true);
        if (sent is not null)
            return v is not { IdleConfirmed: true } ? null   // 车还没报空闲：托板和货物状态不作数
                : v.Carrying == false == (kind == MoveKind.DropOff) ? new VehicleServiceResult(true, "台账已记完成", Empty: kind == MoveKind.PickUp && v.Carrying is null)
                : new VehicleServiceResult(false, $"指令已完成，但车的托板{(kind == MoveKind.DropOff ? "不在低位" : "在低位")}", NeedManual: true);
        int target = (kind == MoveKind.PickUp ? j.Pickup : j.Dropoff).CellIdx;
        if (v is null || v.State == VehicleState.Locating && v.LastConfirmed.CellIdx == target) return null;   // 刚连上，位置还没对上
        if (v.LastConfirmed.CellIdx != target || (v.ReportedCell ?? target) != target || v.StateCause == VehicleStateCause.PositionInconsistent)
        {
            _notAt[j.JobId] = new TaskWait(kind == MoveKind.PickUp ? TaskWait.NotAtPickup : TaskWait.NotAtDropoff, target, RmsId: rms);
            return null;
        }
        if (v.State == VehicleState.Fault) return null;   // 故障、手动：提示由派车执行器写（HintHalted）
        _svc[key] = (kind, _coordinator.ServeJobAsync(j, () => _service(rms, kind, target, j.ClaimVersion)));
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
    /// 车的位置、托板要和人说的一致（取货这一步还要看有货开关），对不上就拒绝并说明；没有强制执行。redispatch 只有解绑用，见 UnbindOnceAsync
    /// </summary>
    public async Task<(bool Done, string Message)> ManualStepAsync(KernelManualAction action, string jobId, bool? loaded = null, bool redispatch = false)
    {
        string? begun = null;   // 已经开始做、只差写完库：做成了就回这一句
        while (true)
        {
            // 拿着锁核对、开始做，放开锁等写库有结果，再从头看还差什么；写完的步骤不会重复写
            Task<(bool Done, string Message)?> rest;
            bool reading = false;
            await _gate.WaitAsync().ConfigureAwait(false);
            try { rest = await ManualStepOnceAsync(action, jobId, loaded, redispatch, begun, x => begun = x).ConfigureAwait(false); }
            catch (NotReadYetException x) { reading = true; rest = WaitAsync(Task.WhenAny(x.Read)); }
            finally
            {
                if (!reading) _coordinator.ForgetTasks(jobId);
                _gate.Release();
            }
            try
            {
                if (await rest.ConfigureAwait(false) is not { } done) continue;
                if (done.Done && action == KernelManualAction.ResendJob) Event($"人工重发 {jobId}：{done.Message}");
                return done;
            }
            catch (Exception ex) { return (false, $"没写进库，请再点一次：{ex.GetBaseException().Message}"); }
        }
    }

    private static Task<(bool Done, string Message)?> Said(bool done, string message) => Task.FromResult<(bool, string)?>((done, message));
    /// <summary>等有了结果再从头看（null）；写不成的抛错</summary>
    private static async Task<(bool Done, string Message)?> WaitAsync(Task wait) { await wait.ConfigureAwait(false); return null; }

    /// <summary>拿着锁做一遍。返回的内层任务放开锁再等：有结论的直接是结论，null = 从头再看一遍</summary>
    private async Task<Task<(bool Done, string Message)?>> ManualStepOnceAsync(KernelManualAction action, string jobId, bool? loaded, bool redispatch, string? begun, Action<string> begin)
    {
        if (_jobs.IsSaving(jobId)) return WaitAsync(_coordinator.WhenDoneAsync(jobId));
        if (_jobs.Get(jobId) is not { Kind: IntentKind.Transport, Status: JobStatus.ManualRequired } j) return Said(begun is not null, begun ?? "作业不在待人工状态");
        if (action == KernelManualAction.UnbindJob) return await UnbindOnceAsync(j, redispatch, begun, begin).ConfigureAwait(false);
        bool rebind = action == KernelManualAction.RebindJob;
        if (rebind && j.ClaimedBy is int bound) return Said(false, $"作业已经绑定车 {bound}");
        // 解绑后作业上没有车号了，原来的车从指令记录里找（最近一条指令是哪台车做的）
        int? car = rebind ? (await _coordinator.TasksAsync(jobId).ConfigureAwait(false)).FirstOrDefault()?.RmsId : j.ClaimedBy;
        if (car is not int rms) return Said(false, rebind ? "没有这个作业的指令记录，找不到原来的车" : "作业已与车解绑，请先重新绑定车");
        var v = (await _vehicles().ConfigureAwait(false)).FirstOrDefault(x => x.RmsId == rms);
        if (!_byJob.TryGetValue(jobId, out var r)) return Said(false, "业务单已删除，只能确认解绑");
        if (r.Status >= 600) return Said(false, "业务单已要求取消或改车，只能确认解绑");
        if (await EndPendingAsync(r).ConfigureAwait(false)) return WaitAsync(PendingOf(r));
        r = _byJob[jobId];
        if (v is null) return Said(false, $"车 {rms} 未在内核登记");
        if (!v.Online) return Said(false, $"车 {rms} 不在线");
        if (!v.IdleConfirmed || v.RouteId is not null) return Said(false, $"车 {rms} 没有报空闲（当前 {v.State}），请先处理故障并复位，等车停稳");
        int step = StepOf(j, r);
        bool atStart = v.LastConfirmed.CellIdx == j.Pickup.CellIdx, atEnd = v.LastConfirmed.CellIdx == j.Dropoff.CellIdx;
        string head = $"第 {step} 步（{StepName(step)}）";
        // 取货这一步要看有货开关；取完货以后只看托板
        string? CargoBad(bool want) => !want ? v.Carrying == false ? null : "车的托板不在低位"
            : v.Carrying == false ? "车的托板不在上位"
            : step == 2 && v.Carrying is null ? "取完货后车的有货开关报无货，请先处理开关（报有货后会自动出发）" : null;

        if (rebind)
        {
            if ((step == 2 ? atStart ? null : $"车不在起点 {r.StartCell}" : CargoBad(true)) is { } bad) return Said(false, $"不能绑定原来的车 {rms}：{bad}");
            return DoneAsync(_coordinator.RebindAsync(jobId, rms, _nowTick()), $"作业 {jobId} 已绑定原来的车 {rms}，停在{head}，请点重发继续");
        }

        if (loaded is not bool onCar) return Said(false, "请先到现场确认货在车上，还是不在车上");
        string? refuse = CargoBad(onCar)
            ?? (step == 2 ? atStart ? null : $"车不在起点 {r.StartCell}"
            : onCar || atEnd ? null : $"货不在车上，车也不在终点 {r.EndCell}；请把货放回车上再重发，或确认解绑");
        if (refuse is not null) return Said(false, $"不能重发{head}：{refuse}");
        // 取货时货已在车上、送货时货已放到终点 = 这一步人工做完了，接着往下走；否则重做这一步（已在终点的会立即到位，接着放货）
        if (!(step == 2 ? onCar : !onCar)) return DoneAsync(_coordinator.RedoStepAsync(jobId, _nowTick()), $"车 {rms} 重新开始{head}");
        string message = step == 2 ? "已确认取货完成，车去终点" : "已确认货放到终点，作业完成";
        begin(message);
        return await (step == 2 ? FinishPickupAsync(j, r, rms) : FinishDropoffAsync(j, r, rms)).ConfigureAwait(false) ? Said(true, message) : WaitAsync(PendingOf(r));

        static async Task<(bool Done, string Message)?> DoneAsync(Task<string?> work, string message) => await work.ConfigureAwait(false) is { } no ? (false, no) : (true, message);
    }

    /// <summary>
    /// 解绑：redispatch = 车释放、单子重新派车（只在停在取货这一步时可以，以前解绑过的也行）；否则单子留着等人完成或取消，不再派车，
    /// 业务行的车号清成 0 才算办完（人工完成看它）。begun 非空 = 作业已经解绑，只差业务行。返回同上
    /// </summary>
    private async Task<Task<(bool Done, string Message)?>> UnbindOnceAsync(JobRecord j, bool redispatch, string? begun, Action<string> begin)
    {
        if (begun is not null)
        {
            if (_byJob.TryGetValue(j.JobId, out var r) && r is { Status: < 600, RmsId: not 0 })
            {
                if (!await WriteAsync(j.JobId, $"进度 {r.Status}/0", () => SaveProgressAsync(r.TaskNo, r.Status, 0)).ConfigureAwait(false)) return WaitAsync(PendingOf(r));
                Remember(r with { RmsId = 0 });
            }
            return Said(true, begun);
        }
        string check = "";
        if (j.ClaimedBy is int rms)
        {
            var v = (await _vehicles().ConfigureAwait(false)).FirstOrDefault(x => x.RmsId == rms);
            if (v is { IdleConfirmed: true, Carrying: not false }) return Said(false, $"车 {rms} 的托板还没放下，请先把货和托板放下，或重发");
            // 故障、离线、停用的车报不了空闲，不拦；其余的等它停稳
            if (v is { IdleConfirmed: false, State: VehicleState.Idle or VehicleState.Working or VehicleState.Locating }) return Said(false, $"车 {rms} 还没报空闲，请等车停稳（车坏了先停用再解绑）");
            if (v is not { IdleConfirmed: true }) check = $"；车 {rms} 没有报空闲，请现场确认货不在车上";
        }
        return FreeAsync();

        async Task<(bool Done, string Message)?> FreeAsync()
        {
            if ((redispatch || j.ClaimedBy is not null) && await _coordinator.UnbindAsync(j.JobId, _nowTick(), redispatch).ConfigureAwait(false) is { } no) return (false, no);
            string text = redispatch ? $"作业 {j.JobId} 已与车解绑，重新派车{check}" : $"作业 {j.JobId} 已与车解绑，不再派车，请现场核对货物（货不在车上）后完成或取消作业{check}";
            if (redispatch) return (true, text);
            begin(text);
            return null;
        }
    }

    /// <summary>作业的业务行是否还在：已绑定的，或作业已建但 job_id 还没写上的（回写失败 / 没更新到，等下一轮补绑）。只有都不是才算“业务行已删除”</summary>
    private bool HasRow(string jobId) => RowOf(jobId) is not null;
    private BusinessTask? RowOf(string jobId) => _byJob.TryGetValue(jobId, out var bound) ? bound
        : long.TryParse(jobId.AsSpan(JobPrefix.Length), out long taskNo) && _rows.TryGetValue(taskNo, out var r) && r.JobId is null && SameOrder(jobId, r) ? r : null;

    private void Remember(BusinessTask r)
    {
        _touched[r.TaskNo] = _scanNo;
        _rows[r.TaskNo] = r;
        if (r.JobId != null) _byJob[r.JobId] = r;
    }

    private void Forget(BusinessTask r)
    {
        _touched[r.TaskNo] = _scanNo;
        _rows.Remove(r.TaskNo);
        _starts.Remove(r.TaskNo);
        if (r.JobId != null)
        {
            _byJob.Remove(r.JobId);
            _failed.Remove(r.JobId);
            Written(r.JobId);
            _serviceDone.RemoveWhere(k => k.StartsWith(r.JobId + "#", StringComparison.Ordinal));
        }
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

    /// <summary>按键限频告警（同一键 WarnRepeatSec 秒内只报一次）</summary>
    private void Warn(string key, string s)
    {
        var now = _utcNow();
        if (_warned.TryGetValue(key, out var last) && (now - last).TotalSeconds < _opt.WarnRepeatSec) return;
        _warned[key] = now;
        lock (_events) _events.Add("告警：" + s);
        _warn(s);
    }
}
