using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;
// shk：迁自 kernel-demo Scheduling.Strategies/Deadlock/DeadlockPolicy.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies;

// yzc: 策略规格 §6 —— 死锁策略。
//      级1（逐台退让/绕行）由内核 Liveness 执行（Liveness.cs 逐台 TryReplan），本策略只给出统一牺牲车顺序并判定级1是否失败；
//      级2 首版关闭（Level2Enabled=false）→ 显式 Skipped，不宣称四级全覆盖（ST-6）；
//      级3 默认 RequestBusiness：结构化 ResequenceRequest + 期限 + 回执；AutoCancelRoute 仅对"授权可中止、空载、可安全停稳"的请求；
//      级4 ManualRequired：不自动删作业/指令/占用，按指纹去重告警。
//      牺牲车统一优先序：作业优先级降序 → OrderTimeUtc 升序 → 车号升序，取最低者起逐台向上（§6.2），不另做加权打分。

public sealed record CycleMember(int RmsId, OrderKey Key, string? JobId, string? RequestId, long ClaimVersion,
    bool Abortable, bool Loaded, bool InUninterruptibleAction);

public enum DeadlockStage { Level1, Level3Requested, Level3Accepted, Level3Cancelled, Level3Rejected, ManualRequired }

/// <summary>yzc: 一个环（或含环强连通分量）的决策输入；TotalWaitSinceTick 独立于指纹变化，不随换环/换车重置。</summary>
public sealed record CycleInfo(
    string Fingerprint,
    IReadOnlyList<CycleMember> Members,
    int NowTick,
    int FirstSeenTick,
    int TotalWaitSinceTick,
    int LastProgressTick,          // yzc: 成员中任一车"到原终点静态距离创新低"的最近拍
    DeadlockStage Stage,
    int StageSinceTick,
    string? DecisionId,
    bool KernelEscalated = false); // yzc: 【章节12-Shk-策略模块】E-12：内核已发 LivenessEvent(CycleEscalated)（首次全员失败）= 级1失败的主判据（单一真源，§12.9）

public enum DeadlockAction { None, WaitLevel1, RequestBusinessResequence, AutoCancelRoute, ManualRequired }

public sealed record ResequenceCandidate(string? JobId, string? RequestId, long ClaimVersion, int RmsId, OrderKey OrderKey, bool Abortable);

public sealed record ResequenceRequest(string DecisionId, string CycleFingerprint, IReadOnlyList<ResequenceCandidate> Candidates,
    string Reason, int CreatedTick, int DeadlineTick, string IdempotencyKey);

public sealed record DeadlockDecision(DeadlockAction Action, IReadOnlyList<int> VictimOrder, string Level2, ResequenceRequest? Request,
    int? CancelRmsId, string Reason);

public sealed class DefaultDeadlockPolicy(StrategyConfig config) : IDeadlockPolicy
{
    private readonly DeadlockConfig _d = config.Deadlock;

    public DeadlockDecision Decide(CycleInfo cycle, StrategySnapshot snap)
    {
        // yzc: 最低优先序车在前（OrderKey 自然序为"最高优先在前"，故取逆序）
        // yzc: 【章节12-Shk-策略模块】E-12：牺牲车顺序直接用内核纯函数 VictimSelection.Order（与内核级1同一口径，不再手写）
        var order = VictimSelection.Order(cycle.Members.Select(m => new VictimCandidate(m.RmsId, m.Key, null)));
        var victims = order.Select(c => c.RmsId).ToList();
        var byRms = cycle.Members.ToDictionary(m => m.RmsId);
        var orderedMembers = victims.Select(id => byRms[id]).ToList();
        string level2 = _d.Level2Enabled ? "Level2NotImplemented→Skipped" : "Skipped(Level2Enabled=false)";
        string decisionId = cycle.DecisionId ?? "DL-" + InputHasher.Sha(cycle.Fingerprint + "@" + cycle.FirstSeenTick);

        DeadlockDecision Manual(string why) => new(DeadlockAction.ManualRequired, victims, level2, null, null, why);

        // yzc: 独立总等待期限：超时直接级4，不因换指纹/换候选续期
        if (cycle.NowTick - cycle.TotalWaitSinceTick >= _d.TotalWaitLimitTicks)
            return Manual($"总等待超过 {_d.TotalWaitLimitTicks} 拍");

        switch (cycle.Stage)
        {
            case DeadlockStage.ManualRequired:
                return new DeadlockDecision(DeadlockAction.None, victims, level2, null, null, "已转人工（去重，不重复告警）");
            case DeadlockStage.Level3Cancelled:
                return new DeadlockDecision(DeadlockAction.None, victims, level2, null, null, "级3已取消，等业务移位/环消解");
            case DeadlockStage.Level3Rejected:
                return Manual("业务拒绝重排");
            case DeadlockStage.Level3Requested:
                return cycle.NowTick - cycle.StageSinceTick >= _d.BusinessReceiptTimeoutTicks
                    ? Manual("业务回执超时")
                    : new DeadlockDecision(DeadlockAction.None, victims, level2, null, null, "等业务回执");
            case DeadlockStage.Level3Accepted:
                // yzc: 业务 Accepted 不等于车已停稳，仍等安全取消证据
                return cycle.NowTick - cycle.StageSinceTick >= _d.CancelConfirmTimeoutTicks
                    ? Manual("取消确认超时")
                    : new DeadlockDecision(DeadlockAction.None, victims, level2, null, null, "等安全取消确认");
        }

        // yzc: 级1：内核逐台退让进行中；静态距离未创新低超过预算或宽限期到 → 视为级1失败
        // yzc: 【章节12-Shk-策略模块】E-12 §12.9：内核已升级（CycleEscalated，首次全员失败）= 级1失败的主判据，立即进级3，不再等宽限期；
        // yzc: 宽限期 / 进展预算只在内核未升级时兜底（活锁：环反复解开又形成、指纹变化时内核登记簿抓不到）
        bool l1Grace = cycle.NowTick - cycle.FirstSeenTick < _d.Level1GraceTicks;
        bool progressing = cycle.NowTick - cycle.LastProgressTick < _d.NoProgressBudgetTicks;
        if (!cycle.KernelEscalated && l1Grace && progressing)
            return new DeadlockDecision(DeadlockAction.WaitLevel1, victims, level2, null, null, "级1由内核逐台退让中");
        string l1Why = cycle.KernelEscalated ? "内核级1全员失败（CycleEscalated）" : "级1宽限期到 / 无进展超预算";

        // yzc: 级2 首版关闭 → 级3
        if (_d.Level3Mode == DeadlockLevel3Mode.Disabled) return Manual($"{l1Why}，级3关闭");
        // yzc: 只可安全中止的业务请求：授权 Abortable、空载、不在不可中止动作中；载货默认不可取消回池
        var abortable = orderedMembers
            .Where(m => m.Abortable && !m.Loaded && !m.InUninterruptibleAction && m.JobId is not null && m.RequestId is not null)
            .ToList();
        if (abortable.Count == 0) return Manual($"{l1Why}，无可安全中止的候选");

        if (_d.Level3Mode == DeadlockLevel3Mode.AutoCancelRoute)
            return new DeadlockDecision(DeadlockAction.AutoCancelRoute, victims, level2, null, abortable[0].RmsId,
                $"{l1Why}：自动取消最低优先序可中止车{abortable[0].RmsId} 的路线（不改作业库，等停稳证据）");

        var req = new ResequenceRequest(decisionId, cycle.Fingerprint,
            abortable.Select(m => new ResequenceCandidate(m.JobId, m.RequestId, m.ClaimVersion, m.RmsId, m.Key, m.Abortable)).ToList(),
            $"死锁{l1Why}，级2未启用", cycle.NowTick, cycle.NowTick + _d.BusinessReceiptTimeoutTicks, decisionId);
        return new DeadlockDecision(DeadlockAction.RequestBusinessResequence, victims, level2, req, null, "请求业务重排（同决策只发一次）");
    }
}

/// <summary>yzc: 业务端口：接收结构化重排请求，回执 Accepted/Rejected/AlreadyCancelled。</summary>
public enum ResequenceReceipt { Accepted, Rejected, AlreadyCancelled }

/// <summary>
/// yzc: 业务侧死锁监督器（demo）：读内核快照 WaitEdges 派生等待图（每次重建，不维护可残留的图），
///      维护每个含环分量的阶段/期限/进展预算，调用 IDeadlockPolicy，按指纹去重输出动作。不改内核判环，不直接操作资源持有。
/// yzc: 【章节12-Shk-策略模块】E-12 §12.9 分工：判环 = 内核纯函数 WaitGraph.Analyze；级1（逐台退让 / 绕行）= 内核执行；
///      级1失败 = 内核活性审计 LivenessEvent(CycleEscalated)（按游标增量消费，CycleResolved / 环消失即清）；
///      本监督器只做业务侧的级3（请求业务重排 / 授权取消）与级4（转人工去重）。旧 Tarjan Sccs 已删除。
/// </summary>
public sealed class DeadlockSupervisor(IDeadlockPolicy policy, SiteMap map)
{
    private sealed class State
    {
        public int FirstSeen;
        public DeadlockStage Stage = DeadlockStage.Level1;
        public int StageSince;
        public string? DecisionId;
        public bool ManualAlarmed;
    }

    private readonly Dictionary<string, State> _cycles = new(StringComparer.Ordinal);
    private readonly Dictionary<int, int> _waitingSince = new();          // yzc: 车进入等待的拍（总等待期限基准）
    private readonly Dictionary<int, (int Goal, int Best, int AtTick)> _progress = new();
    private readonly Dictionary<int, int[]> _hops = new();
    // yzc: 【章节12-Shk-策略模块】E-12：内核已升级的环指纹（来自 LivenessEvent，游标增量消费）
    private readonly HashSet<string> _escalated = new(StringComparer.Ordinal);
    private FeedCursor _cursor = FeedCursor.Start;

    public List<string> Alarms { get; } = new();

    // shk：监督器锁——环状态 / 等待计时 / 进展 / 升级指纹都是普通字典，原来无同步；执行器 Tick 扫描与业务回执（OnReceipt / OnCancelConfirmed，
    // shk：来自控制器线程）会并发访问。公开入口全部在此锁内执行；执行器已持执行器锁再调进来，锁顺序固定为 执行器锁 → 监督器锁【迁移方案§5-C-3】
    private readonly object _sync = new();

    /// <summary>yzc: 【章节12-Shk-策略模块】当前内核已升级的环指纹（诊断 / 验收用）</summary>
    // shk：返回副本，避免调用方遍历时被扫描线程修改【迁移方案§5-C-3】
    public IReadOnlySet<string> KernelEscalated { get { lock (_sync) return new HashSet<string>(_escalated, StringComparer.Ordinal); } }

    /// <summary>shk：告警列表的线程安全副本【迁移方案§5-C-3】</summary>
    public IReadOnlyList<string> AlarmsSnapshot() { lock (_sync) return Alarms.ToList(); }

    /// <summary>yzc: 一次扫描：返回本次需要执行的决策（已去重）。memberInfo 由业务提供成员的作业身份/可中止性。</summary>
    // shk：串行化包装，逻辑见 ScanCore【迁移方案§5-C-3】
    public IReadOnlyList<(CycleInfo Cycle, DeadlockDecision Decision)> Scan(SiteSnapshot kernelSnap, StrategySnapshot snap,
        Func<VehicleView, CycleMember> memberInfo)
    {
        lock (_sync) return ScanCore(kernelSnap, snap, memberInfo);
    }

    private IReadOnlyList<(CycleInfo Cycle, DeadlockDecision Decision)> ScanCore(SiteSnapshot kernelSnap, StrategySnapshot snap,
        Func<VehicleView, CycleMember> memberInfo)
    {
        int now = kernelSnap.NowTick;
        var views = kernelSnap.Vehicles.ToDictionary(v => v.RmsId);
        UpdateProgress(kernelSnap);
        ConsumeLiveness(kernelSnap);
        var waiting = kernelSnap.WaitEdges.Select(e => e.FromRmsId).ToHashSet();
        foreach (var r in waiting) _waitingSince.TryAdd(r, now);
        foreach (var r in _waitingSince.Keys.Where(k => !waiting.Contains(k)).ToList()) _waitingSince.Remove(r);

        var result = new List<(CycleInfo, DeadlockDecision)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // yzc: 【章节9.1-Shk-死锁与活性】判环与内核共用同一实现（单一真源）：WaitGraph.Analyze（与 / 或图约简 + 死锁集合上的 SCC），指纹格式仍是 "C:" + 升序成员
        foreach (var cyc in WaitGraph.Analyze(WaitGraph.FromEdges(kernelSnap.WaitEdges)).Cycles)
        {
            var members = cyc.Members;
            string fp = cyc.Fingerprint;
            seen.Add(fp);
            if (!_cycles.TryGetValue(fp, out var st)) _cycles[fp] = st = new State { FirstSeen = now, StageSince = now };
            int totalSince = members.Min(m => _waitingSince.GetValueOrDefault(m, now));
            int lastProgress = members.Max(m => _progress.TryGetValue(m, out var p) ? p.AtTick : now);
            var info = new CycleInfo(fp, members.Where(views.ContainsKey).Select(m => memberInfo(views[m])).ToList(), now, st.FirstSeen, totalSince,
                lastProgress, st.Stage, st.StageSince, st.DecisionId, _escalated.Contains(fp));
            var dec = policy.Decide(info, snap);
            switch (dec.Action)
            {
                case DeadlockAction.RequestBusinessResequence:
                    st.Stage = DeadlockStage.Level3Requested; st.StageSince = now; st.DecisionId = dec.Request!.DecisionId;
                    result.Add((info, dec));
                    break;
                case DeadlockAction.AutoCancelRoute:
                    st.Stage = DeadlockStage.Level3Accepted; st.StageSince = now;
                    result.Add((info, dec));
                    break;
                case DeadlockAction.ManualRequired:
                    st.Stage = DeadlockStage.ManualRequired; st.StageSince = now;
                    if (!st.ManualAlarmed) { st.ManualAlarmed = true; Alarms.Add($"[{now}] {fp} ManualRequired：{dec.Reason}"); result.Add((info, dec)); }
                    break;
            }
        }
        // yzc: 环消失即清理状态；同事件不刷屏
        foreach (var k in _cycles.Keys.Where(k => !seen.Contains(k)).ToList()) _cycles.Remove(k);
        // yzc: 【章节12-Shk-策略模块】环消失：内核登记簿同样删条目，再形成按新环重新计（与内核同口径）
        _escalated.RemoveWhere(k => !seen.Contains(k));
        return result;
    }

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】E-12：按游标增量消费内核活性审计：CycleEscalated → 记为级1失败；CycleResolved → 清除。
    /// yzc: 缺口 / 内核重启只会漏看升级（退回宽限期 / 进展预算兜底，更晚进级3），不会误判，不需降级处理
    /// </summary>
    private void ConsumeLiveness(SiteSnapshot ks)
    {
        var (_, events, next) = AuditFeed.Read(_cursor, ks.Audit);
        _cursor = next;
        foreach (var e in events.OfType<LivenessEvent>())
        {
            if (e.Fingerprint is null) continue;
            if (e.Kind == LivenessEventKind.CycleEscalated) _escalated.Add(e.Fingerprint);
            else if (e.Kind == LivenessEventKind.CycleResolved) _escalated.Remove(e.Fingerprint);
        }
    }

    /// <summary>yzc: 业务回执（级3）：Accepted → 等取消确认；Rejected → 下次扫描转人工；AlreadyCancelled → 已取消。</summary>
    public void OnReceipt(string fingerprint, ResequenceReceipt receipt, int nowTick)
    {
        lock (_sync)   // shk：业务回执来自控制器线程，与扫描串行【迁移方案§5-C-3】
        {
            if (!_cycles.TryGetValue(fingerprint, out var st) || st.Stage != DeadlockStage.Level3Requested) return;   // yzc: 迟到回执不作用于已变化的环
            st.Stage = receipt switch
            {
                ResequenceReceipt.Accepted => DeadlockStage.Level3Accepted,
                ResequenceReceipt.Rejected => DeadlockStage.Level3Rejected,
                _ => DeadlockStage.Level3Cancelled,
            };
            st.StageSince = nowTick;
        }
    }

    public void OnCancelConfirmed(string fingerprint, int nowTick)
    {
        lock (_sync)   // shk：取消确认与扫描串行【迁移方案§5-C-3】
        {
            if (_cycles.TryGetValue(fingerprint, out var st) && st.Stage == DeadlockStage.Level3Accepted)
            { st.Stage = DeadlockStage.Level3Cancelled; st.StageSince = nowTick; }
        }
    }

    // yzc: 进展预算：按同一作业到原终点静态距离是否"创新低"刷新，往返进格不刷新（避免活锁，K3/ST-21）
    private void UpdateProgress(SiteSnapshot ks)
    {
        foreach (var v in ks.Vehicles)
        {
            var route = ks.Routes.FirstOrDefault(r => r.RmsId == v.RmsId && r.Route.RouteId == v.RouteId);
            if (route is null) { _progress.Remove(v.RmsId); continue; }
            int goal = v.ContinuationGoal ?? route.Route.Poses[^1].CellIdx;
            int d = Hops(goal)[v.LastConfirmed.CellIdx];
            if (!_progress.TryGetValue(v.RmsId, out var p) || p.Goal != goal) _progress[v.RmsId] = (goal, d, ks.NowTick);
            else if (d < p.Best) _progress[v.RmsId] = (goal, d, ks.NowTick);
        }
    }

    private int[] Hops(int goal)
    {
        if (_hops.TryGetValue(goal, out var h)) return h;
        h = new int[map.Cells.Count];
        Array.Fill(h, int.MaxValue / 4);
        var q = new Queue<int>();
        h[goal] = 0; q.Enqueue(goal);
        while (q.Count > 0)
        {
            int c = q.Dequeue(), x = c % map.Width, y = c / map.Width;
            foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= map.Width || ny >= map.Height) continue;
                int n = ny * map.Width + nx;
                if (map.Cells[n].Type == CellType.Wall || h[n] <= h[c] + 1) continue;
                h[n] = h[c] + 1; q.Enqueue(n);
            }
        }
        return _hops[goal] = h;
    }
}
