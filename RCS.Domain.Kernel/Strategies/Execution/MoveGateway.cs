using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Execution/MoveGateway.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Execution，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies.Execution;

// yzc: 策略规格 §2 提交侧目标契约 / §3.6 —— MoveRequest、QueryRequest、CancelRequest、CloseClaim。
//      内核 P0-A（MoveRequest 入口、认领级 fence）不在本轮范围；本文件的 KernelMoveGateway 是"有效认领授权入口"的 demo 替身：
//      在网关进程内持久（内存）保存请求终态与认领级关闭 fence，再映射到内核现有 SubmitMove(…, jobCreatedUtc, requestId)。
//      差距（需 P0-A 补）：fence 不在内核单写者内；旧 SubmitMove 仍可被其他调用方直接绕过；Goal 允许姿态无法透传（内核只收 CellIdx）。

/// <summary>yzc: 绑定本认领/阶段的剩余目标定义（不是能耗估值），用于只读服务重算整单剩余与到桩安全。</summary>
public sealed record RemainingIntentSpec(PoseGoal? NextGoal, MoveKind? NextService, string Description);

public sealed record MoveRequest(string SiteId, string RequestId, int RmsId, string? JobId, int Segment, PoseGoal Goal,
    int Priority, DateTime OrderTimeUtc, DispatchPurpose Purpose, bool Abortable,
    long ClaimVersion, long ExpectedBuildId, long ExpectedConfigVersion, long ExpectedVehicleGeneration,
    RemainingIntentSpec RemainingIntent);

public enum SubmitStatus { Accepted, Queued, Rejected, Unknown }
public sealed record SubmitOutcome(SubmitStatus Status, string Reason);

// yzc: Ended = 内核仍记着该请求，但路线已结束（失败 / 停稳步 / 取消）且没有排队、续程，也没有完成证据——不会再自己推进
// yzc: 【章节12-Shk-策略模块】E-12 §12.5：增 Failed（事件确认：路线失败且未重排）、Closing（收尾中 / 取消中，等停稳证据）。
// yzc: Failed / Rejected / Cancelled 为确定终态（可当拍收尾）；Ended / NotFound 只是快照推断（没有事件时的兜底，按对账期限处理）
public enum RequestState { Accepted, Queued, Completed, Rejected, Cancelled, NotFound, Ended, Failed, Closing }
public enum ClaimCloseState { Closing, Closed }

public interface IMoveGateway
{
    SubmitOutcome Submit(MoveRequest request);
    RequestState QueryRequest(string requestId);
    /// <summary>yzc: 【章节12-Shk-策略模块】E-12：批量查询（实现方应对同一份内核快照、同一次事件拉取作答；默认逐条查询）</summary>
    IReadOnlyDictionary<string, RequestState> QueryRequests(IEnumerable<string> requestIds) =>
        requestIds.Distinct(StringComparer.Ordinal).ToDictionary(id => id, QueryRequest, StringComparer.Ordinal);
    /// <summary>yzc: 【章节12-Shk-策略模块】E-12：请求结束说明（事件折叠出的最近路线状态与原因，写进作业记录；无则 null）</summary>
    string? DescribeRequest(string requestId) => null;
    /// <summary>yzc: 单请求撤销/墓碑，不能单独关闭整次多段认领。</summary>
    bool CancelRequest(string requestId);
    /// <summary>yzc: 先持久关闭该版本所有段（fence 拦截迟到/未登记段），再安全收回已登记请求；全部收尾才 Closed。</summary>
    ClaimCloseState CloseClaim(string siteId, string jobId, long claimVersion);
}

/// <summary>
/// yzc: 【章节12-Shk-策略模块】网关持久日志（§3.6 / §10 / ST-23 的 demo 替身）：请求登记与终态（单请求墓碑）+ 认领级关闭 fence。
///      生命周期独立于网关/执行器实例（相当于数据库），进程"崩溃重启"时新网关用同一日志构造：
///      先恢复 fence 再开放入口；历史 fence 不按 TTL 清掉。正式实现须落库（同一语义）。
/// </summary>
public sealed class GatewayJournal
{
    internal sealed class Rec
    {
        public required MoveRequest Req;
        public RequestState Local = RequestState.NotFound;   // yzc: 网关自身的确定终态（入口拒绝 / 内核同步拒绝）持久保存，供重放查询
        public string Reason = "";
        // yzc: 【章节12-Shk-策略模块】E-12：已请求撤销（写组 W2）。撤销不再一调用就报 Cancelled：以停稳证据 / 事件为准（取消未生效时报 Completed，§10.6）
        public bool CancelRequested;
        // yzc: 【章节12-Shk-策略模块】E-12：本请求的进度（由内核审计事件折叠，写组 W3，与事件游标同一事务）
        public RequestProgress? Progress;
        // shk：提交在途——已登记、正在锁外调用内核 SubmitMove、结果还没写回。在途期间 CloseClaim 视为未收尾、撤销只记标志，
        // shk：结果写回时若发现已被撤销 / 认领已关闭，由提交线程在锁外补发取消，保证 fence 语义不因锁外调用而失效【迁移方案§5-C-5】
        public bool InFlight;
    }

    internal readonly object Lock = new();
    internal readonly Dictionary<string, Rec> Requests = new(StringComparer.Ordinal);
    internal readonly HashSet<(string Site, string Job, long Cv)> ClosedFence = new();
    // yzc: 【章节12-Shk-策略模块】E-12 §12.5 / §12.6：事件游标（最后已消费的内核审计事件），与各请求 Progress 同属写组 W3；
    // yzc: 作业迁移不放进这个事务——执行器按进度幂等推出（崩在中间重放即可）
    internal FeedCursor Cursor = FeedCursor.Start;
    internal int FeedGaps, FeedResets;

    /// <summary>yzc: 【章节12-Shk-策略模块】事件流缺口 / 内核重启次数（降级为快照推断的次数，诊断用）</summary>
    public (int Gaps, int Resets, long CursorSeq) FeedStatus
    {
        get { lock (Lock) return (FeedGaps, FeedResets, Cursor.Seq); }
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】某请求的进度（只读，诊断 / 验收用）</summary>
    public RequestProgress? ProgressOf(string requestId)
    {
        lock (Lock) return Requests.TryGetValue(requestId, out var r) ? r.Progress : null;
    }

    /// <summary>yzc: 已登记的请求（只读拷贝，恢复对账用）。</summary>
    public IReadOnlyList<MoveRequest> Registered()
    {
        lock (Lock) return Requests.Values.Select(r => r.Req).ToList();
    }

    public bool IsFenced(string siteId, string jobId, long claimVersion)
    {
        lock (Lock) return ClosedFence.Contains((siteId, jobId, claimVersion));
    }
}

// yzc: 【章节12-Shk-策略模块】ST-23：网关请求终态与 fence 改存 GatewayJournal，构造时可注入同一日志（模拟执行器崩溃重启）
public sealed class KernelMoveGateway(ISiteRuntime kernel, SiteMap map, Func<long> configVersion, Func<int, long> vehicleGeneration,
    GatewayJournal? journal = null) : IMoveGateway
{
    private readonly GatewayJournal _journal = journal ?? new GatewayJournal();
    private object _lock => _journal.Lock;
    private Dictionary<string, GatewayJournal.Rec> _requests => _journal.Requests;
    private HashSet<(string Site, string Job, long Cv)> _closedFence => _journal.ClosedFence;

    public GatewayJournal Journal => _journal;

    // yzc: 【章节12-Shk-策略模块】E-12：结束说明取自进度记录（路线号 + 迁移 + 原因）
    public string? DescribeRequest(string requestId) =>
        _journal.ProgressOf(requestId) is { } p ? $"路线 {p.RouteId} {p.Detail}" : null;

    /// <summary>
    /// shk：提交分三段（原来整个提交在网关锁内调用内核，所有提交被串行化，线程池并行规划失效，查询也被长时间挡住）：
    /// shk：① 锁内：幂等去重、授权 / fence / 依据校验、登记并标"在途"；② 锁外：调用内核 SubmitMove（可与其它请求并行）；
    /// shk：③ 锁内：写回结果、清"在途"；若在途期间被撤销或认领已关闭，锁外补发取消。锁顺序：网关锁内不再调用内核写入口【迁移方案§5-C-5】
    /// </summary>
    public SubmitOutcome Submit(MoveRequest r)
    {
        GatewayJournal.Rec rec;
        lock (_lock)
        {
            var early = Register(r, out rec);
            if (early is not null) return early;
        }
        return DispatchUnlocked(rec);
    }

    /// <summary>shk：第①段（锁内）：返回非空 = 已有结论直接返回；返回 null = 已登记为在途、需要锁外提交的记录【迁移方案§5-C-5】</summary>
    private SubmitOutcome? Register(MoveRequest r, out GatewayJournal.Rec rec)
    {
        rec = null!;
        {
            // yzc: 幂等：同 ID 同 payload 先去重返回既有状态，不因自身已造成的代次变化重新拒绝（ST-15）；不同 payload → IdempotencyConflict
            if (_requests.TryGetValue(r.RequestId, out var old))
            {
                if (!SamePayload(old.Req, r)) return new SubmitOutcome(SubmitStatus.Rejected, "IdempotencyConflict：同 RequestId 不同 payload");
                // shk：同号请求正在另一线程提交在途：结果未知，调用方按 RequestId 对账，不重复提交【迁移方案§5-C-5】
                if (old.InFlight) return new SubmitOutcome(SubmitStatus.Unknown, "同号请求提交在途，按 RequestId 对账");
                var dedup = QueryUnlocked(old, Observe()) switch
                {
                    // yzc: 【章节12-Shk-策略模块】E-12：收尾中 / 取消中也算已被内核接收（不重发，等停稳证据）
                    RequestState.Accepted or RequestState.Completed or RequestState.Closing => new SubmitOutcome(SubmitStatus.Accepted, "重发去重"),
                    RequestState.Queued => new SubmitOutcome(SubmitStatus.Queued, "重发去重"),
                    RequestState.Rejected or RequestState.Cancelled => new SubmitOutcome(SubmitStatus.Rejected, "历史终态：" + old.Reason),
                    RequestState.Failed => new SubmitOutcome(SubmitStatus.Rejected, "历史终态：路线失败未重排 " + old.Progress?.Detail),
                    // yzc: 已在内核侧结束未完成：同号重发不会重新规划（内核按幂等回“处理中”），按确定拒绝返回，由执行器收尾
                    RequestState.Ended => new SubmitOutcome(SubmitStatus.Rejected, "请求已在内核侧结束（未完成）"),
                    _ => null,   // yzc: NotFound：同 ID 重发（下发未知对账）
                };
                if (dedup is not null) return dedup;
                old.InFlight = true;   // shk：NotFound 同号重发：标在途，锁外重新提交【迁移方案§5-C-5】
                rec = old;
                return null;
            }
            // yzc: 授权入口：自动业务请求（含充电/移位）必须有稳定非空 JobId/ClaimVersion
            if (r.Purpose is not (DispatchPurpose.Manual or DispatchPurpose.Evasion) && (string.IsNullOrEmpty(r.JobId) || r.ClaimVersion <= 0))
                return Remember(r, RequestState.Rejected, "未授权：缺 JobId/ClaimVersion");
            // yzc: 【章节12-Shk-策略模块】停靠用途授权（规格 §4.4.1 / C5 / ST-19）：充电位不标 NoStop，但只有有效 Charging 请求可作末步；
            //      普通作业/移位/退让用途以充电位为终点一律拒绝（人工接管走受控入口除外）。避让候选/最终停靠侧同一规则见 FourWayEvasionGenerator 与 SiteRuntime.Evasion
            if (r.Goal.CellIdx >= 0 && r.Goal.CellIdx < map.Cells.Count && map.Cells[r.Goal.CellIdx].Type == CellType.Charger
                && r.Purpose is not (DispatchPurpose.Charging or DispatchPurpose.Manual))
                return Remember(r, RequestState.Rejected, $"停靠用途未授权：充电位只允许 Charging 末步（{r.Purpose}）");
            // yzc: 认领级关闭 fence：拦截该版本尚未登记的段2或其他迟到段（ST-14）
            if (r.JobId is not null && _closedFence.Contains((r.SiteId, r.JobId, r.ClaimVersion)))
                return Remember(r, RequestState.Rejected, "ClaimClosed：认领已关闭");
            // yzc: 首次登记校验依据：Build/Config/本车 Generation
            if (r.ExpectedBuildId != map.BuildId) return Remember(r, RequestState.Rejected, $"BuildId 不符 {r.ExpectedBuildId}≠{map.BuildId}");
            if (r.ExpectedConfigVersion != configVersion()) return Remember(r, RequestState.Rejected, "ConfigVersion 不符");
            if (r.ExpectedVehicleGeneration != vehicleGeneration(r.RmsId)) return Remember(r, RequestState.Rejected, "车辆代次不符（依据过期）");
            rec = new GatewayJournal.Rec { Req = r, InFlight = true };   // shk：登记即标在途，锁外提交【迁移方案§5-C-5】
            _requests[r.RequestId] = rec;
            return null;
        }
    }

    // yzc: payload 按值比较（PoseGoal 内含列表，record 默认是引用相等），用规范 JSON 判同
    private static bool SamePayload(MoveRequest a, MoveRequest b) =>
        System.Text.Json.JsonSerializer.Serialize(a) == System.Text.Json.JsonSerializer.Serialize(b);

    private SubmitOutcome Remember(MoveRequest r, RequestState s, string reason)
    {
        _requests[r.RequestId] = new GatewayJournal.Rec { Req = r, Local = s, Reason = reason };
        return new SubmitOutcome(SubmitStatus.Rejected, reason);
    }

    /// <summary>
    /// shk：第②③段：锁外调用内核提交，再锁内写回结果并清在途；在途期间被撤销 / 认领关闭且内核已接收 → 锁外补发取消（只记标志、终态以停稳证据为准）【迁移方案§5-C-5】
    /// </summary>
    private SubmitOutcome DispatchUnlocked(GatewayJournal.Rec rec)
    {
        var r = rec.Req;
        SubmitOutcome outcome;
        try
        {
            // yzc: 统一时间键：传作业创建 UTC（OrderTimeUtc），不让内核用提交拍刷新年龄（§6.2 / D4）
            var res = kernel.SubmitMove(r.RmsId, r.Goal.CellIdx, r.Priority, r.JobId, false, r.OrderTimeUtc, r.RequestId,
                                       r.ClaimVersion > 0 ? r.ClaimVersion : null);   // shk：线 B：传业务认领版本（内部 / 人工移动无认领为 null）【迁移方案§2.3.8】
            outcome = Classify(res);
        }
        catch (Exception ex)
        {
            outcome = new SubmitOutcome(SubmitStatus.Unknown, "提交异常：" + ex.Message);   // yzc: 结果未知：保留认领，按 RequestId 对账
        }
        bool cancelNow;
        lock (_lock)
        {
            rec.InFlight = false;
            if (outcome.Status == SubmitStatus.Rejected)
            {
                rec.Local = RequestState.Rejected;
                rec.Reason = outcome.Reason;
            }
            // shk：在途期间已被撤销或认领已关闭，而内核接收了（或结果未知）→ 需要补发取消【迁移方案§5-C-5】
            cancelNow = rec.CancelRequested && outcome.Status is SubmitStatus.Accepted or SubmitStatus.Queued or SubmitStatus.Unknown;
        }
        if (cancelNow) kernel.Manual(new ManualCommand.CancelRoute(r.RmsId, CancelMode.Immediate));   // shk：锁外调用内核【迁移方案§5-C-5】
        return outcome;
    }

    /// <summary>shk：把内核提交结果映射为网关结果（纯函数，原 Dispatch 的分类逻辑不变）【迁移方案§5-C-5】</summary>
    private static SubmitOutcome Classify(MoveResult res)
    {
        if (res.Outcome is CommitOutcome.DispatchUnknown or CommitOutcome.PersistFailed)
            return new SubmitOutcome(SubmitStatus.Unknown, $"{res.Outcome}：{res.Message}");
        if (res.Accepted && !res.Queued) return new SubmitOutcome(SubmitStatus.Accepted, res.Message);
        if (res.Queued) return new SubmitOutcome(SubmitStatus.Queued, $"{res.FailReason} {res.Message}");
        return new SubmitOutcome(SubmitStatus.Rejected, $"{res.FailReason} {res.Message}");
    }

    public RequestState QueryRequest(string requestId)
    {
        lock (_lock) return _requests.TryGetValue(requestId, out var rec) ? QueryUnlocked(rec, Observe()) : RequestState.NotFound;
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】E-12：批量查询（同一份内核快照、同一次事件拉取），执行器对账一拍只取一次数</summary>
    public IReadOnlyDictionary<string, RequestState> QueryRequests(IEnumerable<string> requestIds)
    {
        lock (_lock)
        {
            var ks = Observe();
            var res = new Dictionary<string, RequestState>(StringComparer.Ordinal);
            foreach (var id in requestIds)
                res[id] = _requests.TryGetValue(id, out var rec) ? QueryUnlocked(rec, ks) : RequestState.NotFound;
            return res;
        }
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】事件流告警（缺口 / 内核重启降级，每次一条）</summary>
    public List<string> Alarms { get; } = new();

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】E-12 §12.5：取一次内核快照，按游标增量消费审计事件（RouteStateChanged / RequestFinished），
    /// yzc: 折叠进已登记请求的进度（RequestProgressRules.Fold），游标与进度同属写组 W3（这里与请求表同锁，等价单事务）。
    /// yzc: 缺口（环形缓冲已覆盖游标之后的事件）/ 内核重启（序号从头计）→ 告警一次，本次能看到的事件照常折叠，没有事件的请求按快照推断兜底
    /// </summary>
    private SiteSnapshot Observe()
    {
        var ks = kernel.Query();
        var cur = _journal.Cursor;
        var (check, events, next) = AuditFeed.Read(cur, ks.Audit);
        if (check == FeedCheck.Gap) { _journal.FeedGaps++; Alarms.Add($"[{ks.NowTick}] 指令进度事件缺口：游标 {cur.Seq}，缓冲最早 {events[0].Seq}，降级为快照推断"); }
        if (check == FeedCheck.Reset) { _journal.FeedResets++; Alarms.Add($"[{ks.NowTick}] 指令进度事件序号回退（内核重启），游标 {cur.Seq} 从头消费"); }
        foreach (var e in events)
        {
            string? rid = e switch { RouteStateChanged r => r.RequestId, RequestEnded f => f.RequestId, _ => null };   // yzc: 【章节12-Shk-策略模块】E-13
            if (rid is not null && _requests.TryGetValue(rid, out var rec))
                rec.Progress = RequestProgressRules.Fold(rec.Progress, rid, e);
        }
        _journal.Cursor = next;   // yzc: 进度与游标同一写组 W3（同锁内一起改）
        return ks;
    }

    // yzc: 【章节12-Shk-策略模块】E-12：分类交给纯函数 RequestProgressRules.Classify（事件为主、快照为辅）；网关只叠加自身的确定拒绝
    private static RequestState QueryUnlocked(GatewayJournal.Rec rec, SiteSnapshot ks)
    {
        if (rec.Local == RequestState.Rejected) return rec.Local;
        var v = ks.Vehicles.FirstOrDefault(x => x.RmsId == rec.Req.RmsId);
        return RequestProgressRules.Classify(rec.Progress, v, rec.Req.RequestId, rec.CancelRequested);
    }

    public bool CancelRequest(string requestId)
    {
        int? cancelRms = null;
        lock (_lock)
        {
            if (!_requests.TryGetValue(requestId, out var rec)) return false;
            // shk：提交在途：只记撤销标志，由提交线程写回结果时补发取消（此刻内核里可能还没有这条请求）【迁移方案§5-C-5】
            if (rec.InFlight) { rec.CancelRequested = true; rec.Reason = "已撤销"; return true; }
            var st = QueryUnlocked(rec, Observe());
            if (st is RequestState.Accepted or RequestState.Queued)
                cancelRms = rec.Req.RmsId;   // shk：先在锁内定下要取消的车，锁外再调内核【迁移方案§5-C-5】
            // yzc: 【章节12-Shk-策略模块】E-12：只记"已请求撤销"，不提前报 Cancelled——车仍在路线 / 收尾里报 Closing，先走完（取消未生效）报 Completed
            if (st is not RequestState.Completed) { rec.CancelRequested = true; rec.Reason = "已撤销"; }
        }
        if (cancelRms is int rms) kernel.Manual(new ManualCommand.CancelRoute(rms, CancelMode.Immediate));   // shk：锁外调用内核写入口【迁移方案§5-C-5】
        return true;
    }

    public ClaimCloseState CloseClaim(string siteId, string jobId, long claimVersion)
    {
        var cancelRms = new List<int>();   // shk：锁内收集要取消的车，锁外统一调内核【迁移方案§5-C-5】
        bool allSettled = true;
        lock (_lock)
        {
            // yzc: 先落 fence（禁止任何新段登记），再收尾已登记请求；重放 CloseClaim 返回当前收尾状态
            _closedFence.Add((siteId, jobId, claimVersion));
            var ks = Observe();   // yzc: 【章节12-Shk-策略模块】E-12：一次取数，逐条请求共用
            foreach (var rec in _requests.Values.Where(x => x.Req.SiteId == siteId && x.Req.JobId == jobId && x.Req.ClaimVersion == claimVersion))
            {
                // shk：提交在途的请求：结果未写回前不能判收尾；记撤销标志，提交线程写回时若内核已接收会补发取消【迁移方案§5-C-5】
                if (rec.InFlight)
                {
                    rec.CancelRequested = true;
                    rec.Reason = "认领关闭";
                    allSettled = false;
                    continue;
                }
                var st = QueryUnlocked(rec, ks);
                if (st is RequestState.Accepted or RequestState.Queued)
                {
                    cancelRms.Add(rec.Req.RmsId);
                    rec.CancelRequested = true;   // yzc: 【章节12-Shk-策略模块】E-12：只记已请求撤销，终态以停稳证据为准
                    rec.Reason = "认领关闭";
                    allSettled = false;
                }
                // yzc: 设备停稳证据：车不在收尾中、无路线、无排队；否则保持 Closing（不按 TTL 清）
                var v = ks.Vehicles.FirstOrDefault(x => x.RmsId == rec.Req.RmsId);
                if (v is not null && v.RequestId == rec.Req.RequestId && (v.RouteId is not null || v.Closing || v.PendingGoal is not null))
                    allSettled = false;
            }
        }
        foreach (int rms in cancelRms) kernel.Manual(new ManualCommand.CancelRoute(rms, CancelMode.Immediate));   // shk：锁外调用内核写入口【迁移方案§5-C-5】
        return allSettled ? ClaimCloseState.Closed : ClaimCloseState.Closing;
    }

    /// <summary>shk：网关告警列表的线程安全副本（Alarms 在锁内追加，外部直接遍历会与 Observe 并发）【迁移方案§5-C-5】</summary>
    public IReadOnlyList<string> AlarmsSnapshot() { lock (_lock) return Alarms.ToList(); }
}
