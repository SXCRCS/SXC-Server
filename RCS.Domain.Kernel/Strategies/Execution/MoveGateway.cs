using System.Collections.Concurrent;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Strategies.Trial;

namespace Kean.Domain.Kernel.Strategies.Execution;

// 提交侧目标契约 /—— MoveRequest、QueryRequest、CancelRequest、CloseClaim。
// 已落地：请求准入（授权 / 充电位用途 / 依据）、请求账本（同号去重与终态）、认领级关闭 fence 都在内核单写者里（SiteRuntime.SubmitEnter /
// RequestTracker 账本，落 move_request / claim_fence），SubmitMoveAsync 必须声明来源，没有绕过入口；本文件的 KernelMoveGateway 只做翻译。
// 仍存在的差距：Goal 允许姿态无法透传（内核只收 CellIdx）。

/// <summary>绑定本认领/阶段的剩余目标定义（不是能耗估值），用于只读服务重算整单剩余与到桩安全。</summary>
public sealed record RemainingIntentSpec(PoseGoal? NextGoal, MoveKind? NextService, string Description);

public sealed record MoveRequest(string SiteId, string RequestId, int RmsId, string? JobId, int Segment, PoseGoal Goal,
    int Priority, DateTime OrderTimeUtc, DispatchPurpose Purpose, bool Abortable,
    long ClaimVersion, long ExpectedBuildId, long ExpectedConfigVersion, long ExpectedVehicleGeneration,
    RemainingIntentSpec RemainingIntent);

public enum SubmitStatus { Accepted, Queued, Rejected, Unknown }
/// <summary>NoPath = 地图上没有路；BlockedBy = 会和这台车在提升机口互相堵死；Saved = 内核接下了、还在写库，写库有结果时的结论（拿着锁时不要直接等）</summary>
public sealed record SubmitOutcome(SubmitStatus Status, string Reason, bool NoPath = false, int? BlockedBy = null, Task<SubmitOutcome>? Saved = null);

// Ended = 内核仍记着该请求，但路线已结束（失败 / 停稳步 / 取消）且没有排队、续程，也没有完成证据——不会再自己推进
// 增 Failed（事件确认：路线失败且未重排）、Closing（收尾中 / 取消中，等停稳证据）。
// Failed / Rejected / Cancelled 为确定终态（可当拍收尾）；Ended / NotFound 只是快照推断（再确认一次才收尾）
// Saving = 内核刚接下、或刚结束，还没写进库：先等着，下一次再问
public enum RequestState { Accepted, Queued, Completed, Rejected, Cancelled, NotFound, Ended, Failed, Closing, Saving }
public enum ClaimCloseState { Closing, Closed }

public interface IMoveGateway
{
    Task<SubmitOutcome> SubmitAsync(MoveRequest request);
    Task<RequestState> QueryRequestAsync(string requestId);
    /// <summary>批量查询（实现方应对同一份内核快照、同一次事件拉取作答；默认逐条查询）</summary>
    async Task<IReadOnlyDictionary<string, RequestState>> QueryRequestsAsync(IEnumerable<string> requestIds)
    {
        var map = new Dictionary<string, RequestState>(StringComparer.Ordinal);
        foreach (var id in requestIds.Distinct(StringComparer.Ordinal))
            map[id] = await QueryRequestAsync(id).ConfigureAwait(false);
        return map;
    }
    /// <summary>请求结束说明（事件折叠出的最近路线状态与原因，写进作业记录；无则 null）</summary>
    string? DescribeRequest(string requestId) => null;
    /// <summary>单请求撤销/墓碑，不能单独关闭整次多段认领。</summary>
    Task<bool> CancelRequestAsync(string requestId);
    /// <summary>先持久关闭该版本所有段（fence 拦截迟到/未登记段），再安全收回已登记请求；全部收尾才 Closed。</summary>
    Task<ClaimCloseState> CloseClaimAsync(string siteId, string jobId, long claimVersion);
    /// <summary>同上，关闭记录还在写库的，等写完再看一次；返回关完了没有</summary>
    Task<bool> CloseClaimSavedAsync(string jobId, long claimVersion);
    /// <summary>补关没人用的认领：不在 active（没结束的作业现在用的认领）里、也没有车拿着的；返回补关了几个</summary>
    Task<int> CloseStaleClaimsAsync(IReadOnlyCollection<(string JobId, long ClaimVersion)> active);
    /// <summary>告诉内核任务占用了哪些格（选停点用）</summary>
    Task SetTrafficPlanAsync(TrafficPlan plan);
    /// <summary>告诉内核哪些作业的站台现在能进</summary>
    Task SetPortsAsync(IReadOnlySet<string> open);
    /// <summary>取走内核让不开的堵车</summary>
    Task<IReadOnlyList<JamReport>> TakeJamsAsync();
    /// <summary>取走内核攒下的避让统计（按路段）</summary>
    Task<IReadOnlyList<SegmentStat>> DrainEvasionStatsAsync();
    /// <summary>启用的软单向路段：路段编号 → 是不是格号变大的方向</summary>
    Task SetOneWayAsync(IReadOnlyDictionary<int, bool> segments);
    /// <summary>请内核给停着的车选一个久停的点；clearWay = 都去不了时，按能让开的车都让开了再选。选不出返回 null</summary>
    Task<int?> PickParkingAsync(int rmsId, int? goal = null, IReadOnlySet<int>? avoid = null, bool clearWay = false);
}

/// <summary>
/// 移动网关 = 策略层与内核之间的纯翻译：MoveRequest → 内核提交参数（来源 + 准入依据 + 内容摘要），内核结果 → SubmitOutcome / RequestState / ClaimCloseState。
/// 请求登记、同号去重、认领 fence、撤销、收尾判定全部在内核单写者里（SiteRuntime + RequestTracker 请求账本，落 move_request / claim_fence），
/// 网关不持有任何决策状态、不加锁。
/// 唯一的缓存是给同步接口 DescribeRequest 用的结束说明，只做展示
/// </summary>
public sealed class KernelMoveGateway(ISiteRuntime kernel) : IMoveGateway
{
    private const int DescribeKept = 5000;
    private readonly ConcurrentDictionary<string, string> _describe = new(StringComparer.Ordinal);

    // 结束说明（路线号 + 结束原因），取自最近一次查询
    public string? DescribeRequest(string requestId) => _describe.TryGetValue(requestId, out var d) ? d : null;

    public async Task<SubmitOutcome> SubmitAsync(MoveRequest r)
    {
        // 段2（取货后送货）不带车辆依据：车与目标在认领时已定，不是按快照选车的决策，有效性由认领 fence 保证；
        // 取货刚完成时车的载货 / 高度 / 位姿还在变，按实时状态比对会误判"依据过期"，而段2 被拒会让载货作业直接转人工
        var admission = new MoveAdmission(AuthorityOf(r.Purpose), PayloadHash(r), r.Segment,
                                          r.ExpectedBuildId, r.ExpectedConfigVersion, r.Segment >= 2 ? null : r.ExpectedVehicleGeneration,
                                          Service: r.Purpose is DispatchPurpose.JobEmpty or DispatchPurpose.JobLoaded);
        try
        {
            // 统一时间键：传作业创建 UTC（OrderTimeUtc），不让内核用提交拍刷新年龄
            var res = await kernel.SubmitMoveAsync(admission, r.RmsId, r.Goal.CellIdx, r.Priority, r.JobId, false, r.OrderTimeUtc, r.RequestId,
                                                   r.ClaimVersion > 0 ? r.ClaimVersion : null).ConfigureAwait(false);   // 传业务认领版本（内部 / 人工移动无认领为 null）
            return res.Outcome == CommitOutcome.InProgress ? Classify(res) with { Saved = SavedAsync(r.RmsId, res) } : Classify(res);
        }
        catch (Exception ex)
        {
            return new SubmitOutcome(SubmitStatus.Unknown, "提交异常：" + ex.Message);   // 结果未知：保留认领，按 RequestId 对账
        }
    }

    private async Task<SubmitOutcome> SavedAsync(int rms, MoveResult res)
    {
        try { return Classify(await kernel.MoveSavedAsync(rms, res).ConfigureAwait(false)); }
        catch (Exception ex) { return new SubmitOutcome(SubmitStatus.Unknown, "等写库时出错：" + ex.Message); }
    }

    public async Task<RequestState> QueryRequestAsync(string requestId) =>
        (await QueryRequestsAsync(new[] { requestId }).ConfigureAwait(false))[requestId];

    /// <summary>批量查询（内核一条查询消息、同一时刻的一致视图），执行器对账一拍只取一次数</summary>
    public async Task<IReadOnlyDictionary<string, RequestState>> QueryRequestsAsync(IEnumerable<string> requestIds)
    {
        var ids = requestIds.Distinct(StringComparer.Ordinal).ToList();
        var st = await kernel.QueryRequestsAsync(ids).ConfigureAwait(false);
        if (_describe.Count > DescribeKept) _describe.Clear();
        var res = new Dictionary<string, RequestState>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var s = st[id];
            res[id] = StateOf(s);
            if (s.Known && (s.RouteId != null || s.Detail != null)) _describe[id] = $"路线 {s.RouteId} {s.Detail ?? s.Reason}";
        }
        return res;
    }

    public Task SetTrafficPlanAsync(TrafficPlan plan) => kernel.SetTrafficPlanAsync(plan);
    public Task SetPortsAsync(IReadOnlySet<string> open) => kernel.SetPortsAsync(open);
    public Task<IReadOnlyList<JamReport>> TakeJamsAsync() => kernel.TakeJamsAsync();
    public Task<IReadOnlyList<SegmentStat>> DrainEvasionStatsAsync() => kernel.DrainEvasionStatsAsync();
    public Task SetOneWayAsync(IReadOnlyDictionary<int, bool> segments) => kernel.SetOneWayAsync(segments);
    public Task<int?> PickParkingAsync(int rmsId, int? goal, IReadOnlySet<int>? avoid, bool clearWay) => kernel.PickParkingAsync(rmsId, goal, avoid, clearWay);

    public Task<bool> CancelRequestAsync(string requestId) => kernel.CancelRequestAsync(requestId);

    // 内核实例即场地，siteId 不再参与 fence 键
    public async Task<ClaimCloseState> CloseClaimAsync(string siteId, string jobId, long claimVersion) =>
        await kernel.CloseClaimAsync(jobId, claimVersion).ConfigureAwait(false) ? ClaimCloseState.Closed : ClaimCloseState.Closing;

    public Task<bool> CloseClaimSavedAsync(string jobId, long claimVersion) => kernel.CloseClaimSavedAsync(jobId, claimVersion);

    public Task<int> CloseStaleClaimsAsync(IReadOnlyCollection<(string JobId, long ClaimVersion)> active) => kernel.CloseStaleClaimsAsync(active);

    /// <summary>策略用途 → 内核来源（内核不依赖策略层枚举）</summary>
    private static MoveAuthority AuthorityOf(DispatchPurpose p) => p switch
    {
        DispatchPurpose.Charging => MoveAuthority.Charging,
        DispatchPurpose.Manual => MoveAuthority.Manual,
        DispatchPurpose.Evasion => MoveAuthority.Evasion,
        _ => MoveAuthority.Business,   // JobEmpty / JobLoaded / Relocation / LayerRebalance
    };

    // payload 按值比较（PoseGoal 内含列表，record 默认是引用相等），用规范 JSON 判同；改传摘要，由内核账本比对
    private static string PayloadHash(MoveRequest r) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(r))));

    /// <summary>把内核提交结果映射为网关结果（纯函数）；InProgress（正在规划、还在写库）按结果未知、按请求号对账</summary>
    private static SubmitOutcome Classify(MoveResult res)
    {
        if (res.Outcome is CommitOutcome.DispatchUnknown or CommitOutcome.InProgress)
            return new SubmitOutcome(SubmitStatus.Unknown, $"{res.Outcome}：{res.Message}");
        string msg = res.FailReason == RouteFailReason.None ? res.Message : $"{res.FailReason} {res.Message}";
        if (res.Accepted && !res.Queued) return new SubmitOutcome(SubmitStatus.Accepted, res.Message);
        if (res.Queued) return new SubmitOutcome(SubmitStatus.Queued, msg);
        return new SubmitOutcome(SubmitStatus.Rejected, msg, res.FailReason == RouteFailReason.NoPath, res.BlockedBy);
    }

    /// <summary>
    /// 内核事实 → 请求状态：确定拒绝 / 唯一出口结局优先（权威终态）；规划途中按已受理（已撤销则收尾中）；
    /// 其余交给 RequestProgressRules.Classify 按车辆视图判（仍被槽位持有 → 受理 / 排队 / 收尾中；墓碑；都没有 → Ended / NotFound 兜底）
    /// </summary>
    private static RequestState StateOf(KernelRequestStatus s)
    {
        if (!s.Known) return RequestState.NotFound;
        if (s.Saving) return RequestState.Saving;
        if (s.State == MoveRequestState.Rejected) return RequestState.Rejected;
        if (s.Outcome is RequestOutcome o) return RequestProgressRules.Of(o);
        if (s.Planning) return s.CancelRequested ? RequestState.Closing : RequestState.Accepted;
        return RequestProgressRules.Classify(s.Vehicle, s.RequestId, s.CancelRequested);
    }
}
