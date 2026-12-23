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
// shk：迁自 kernel-demo Scheduling.Strategies/Execution/MoveGateway.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Strategies.Execution，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】

namespace Kean.Domain.Kernel.Strategies.Execution;

// yzc: 策略规格 §2 提交侧目标契约 / §3.6 —— MoveRequest、QueryRequest、CancelRequest、CloseClaim。
// shk：【P0-A】已落地：请求准入（授权 / 充电位用途 / 依据）、请求账本（同号去重与终态）、认领级关闭 fence 都在内核单写者里（SiteRuntime.SubmitEnter /
// shk：RequestTracker 账本，落 move_request / claim_fence），SubmitMoveAsync 必须声明来源，没有绕过入口；本文件的 KernelMoveGateway 只做翻译。
// yzc: 仍存在的差距：Goal 允许姿态无法透传（内核只收 CellIdx）。

/// <summary>yzc: 绑定本认领/阶段的剩余目标定义（不是能耗估值），用于只读服务重算整单剩余与到桩安全。</summary>
public sealed record RemainingIntentSpec(PoseGoal? NextGoal, MoveKind? NextService, string Description);

public sealed record MoveRequest(string SiteId, string RequestId, int RmsId, string? JobId, int Segment, PoseGoal Goal,
    int Priority, DateTime OrderTimeUtc, DispatchPurpose Purpose, bool Abortable,
    long ClaimVersion, long ExpectedBuildId, long ExpectedConfigVersion, long ExpectedVehicleGeneration,
    RemainingIntentSpec RemainingIntent);

public enum SubmitStatus { Accepted, Queued, Rejected, Unknown }
/// <summary>NoPath = 地图上没有路；BlockedBy = 会和这台车在提升机口互相堵死</summary>
public sealed record SubmitOutcome(SubmitStatus Status, string Reason, bool NoPath = false, int? BlockedBy = null);

// yzc: Ended = 内核仍记着该请求，但路线已结束（失败 / 停稳步 / 取消）且没有排队、续程，也没有完成证据——不会再自己推进
// yzc: 【章节12-Shk-策略模块】E-12 §12.5：增 Failed（事件确认：路线失败且未重排）、Closing（收尾中 / 取消中，等停稳证据）。
// yzc: Failed / Rejected / Cancelled 为确定终态（可当拍收尾）；Ended / NotFound 只是快照推断（再确认一次才收尾）
public enum RequestState { Accepted, Queued, Completed, Rejected, Cancelled, NotFound, Ended, Failed, Closing }
public enum ClaimCloseState { Closing, Closed }

public interface IMoveGateway
{
    Task<SubmitOutcome> SubmitAsync(MoveRequest request);
    Task<RequestState> QueryRequestAsync(string requestId);
    /// <summary>yzc: 【章节12-Shk-策略模块】E-12：批量查询（实现方应对同一份内核快照、同一次事件拉取作答；默认逐条查询）</summary>
    async Task<IReadOnlyDictionary<string, RequestState>> QueryRequestsAsync(IEnumerable<string> requestIds)
    {
        var map = new Dictionary<string, RequestState>(StringComparer.Ordinal);
        foreach (var id in requestIds.Distinct(StringComparer.Ordinal))
            map[id] = await QueryRequestAsync(id).ConfigureAwait(false);
        return map;
    }
    /// <summary>yzc: 【章节12-Shk-策略模块】E-12：请求结束说明（事件折叠出的最近路线状态与原因，写进作业记录；无则 null）</summary>
    string? DescribeRequest(string requestId) => null;
    /// <summary>yzc: 单请求撤销/墓碑，不能单独关闭整次多段认领。</summary>
    Task<bool> CancelRequestAsync(string requestId);
    /// <summary>yzc: 先持久关闭该版本所有段（fence 拦截迟到/未登记段），再安全收回已登记请求；全部收尾才 Closed。</summary>
    Task<ClaimCloseState> CloseClaimAsync(string siteId, string jobId, long claimVersion);
    /// <summary>告诉内核任务占用了哪些格（选停点用）</summary>
    Task SetTrafficPlanAsync(TrafficPlan plan);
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
/// shk：【P0-A】移动网关 = 策略层与内核之间的纯翻译：MoveRequest → 内核提交参数（来源 + 准入依据 + 内容摘要），内核结果 → SubmitOutcome / RequestState / ClaimCloseState。
/// shk：请求登记、同号去重、认领 fence、撤销、收尾判定全部在内核单写者里（SiteRuntime + RequestTracker 请求账本，落 move_request / claim_fence），
/// shk：网关不持有任何决策状态、不加锁，原 GatewayJournal / 在途标志 / 锁外写回 / 补发取消 / 审计事件游标整体删除（评审 A-1 的竞态随之消失）。
/// shk：唯一的缓存是给同步接口 DescribeRequest 用的结束说明，只做展示
/// </summary>
public sealed class KernelMoveGateway(ISiteRuntime kernel) : IMoveGateway
{
    private const int DescribeKept = 5000;
    private readonly ConcurrentDictionary<string, string> _describe = new(StringComparer.Ordinal);

    // yzc: 【章节12-Shk-策略模块】E-12：结束说明（路线号 + 结束原因），取自最近一次查询
    public string? DescribeRequest(string requestId) => _describe.TryGetValue(requestId, out var d) ? d : null;

    public async Task<SubmitOutcome> SubmitAsync(MoveRequest r)
    {
        // shk：【P0-A】段2（取货后送货）不带车辆依据：车与目标在认领时已定，不是按快照选车的决策，有效性由认领 fence 保证；
        // shk：取货刚完成时车的载货 / 高度 / 位姿还在变，按实时状态比对会误判"依据过期"，而段2 被拒会让载货作业直接转人工
        var admission = new MoveAdmission(AuthorityOf(r.Purpose), PayloadHash(r), r.Segment,
                                          r.ExpectedBuildId, r.ExpectedConfigVersion, r.Segment >= 2 ? null : r.ExpectedVehicleGeneration,
                                          Service: r.Purpose is DispatchPurpose.JobEmpty or DispatchPurpose.JobLoaded);
        try
        {
            // yzc: 统一时间键：传作业创建 UTC（OrderTimeUtc），不让内核用提交拍刷新年龄（§6.2 / D4）
            var res = await kernel.SubmitMoveAsync(admission, r.RmsId, r.Goal.CellIdx, r.Priority, r.JobId, false, r.OrderTimeUtc, r.RequestId,
                                                   r.ClaimVersion > 0 ? r.ClaimVersion : null).ConfigureAwait(false);   // shk：线 B：传业务认领版本（内部 / 人工移动无认领为 null）【迁移方案§2.3.8】
            return Classify(res);
        }
        catch (Exception ex)
        {
            return new SubmitOutcome(SubmitStatus.Unknown, "提交异常：" + ex.Message);   // yzc: 结果未知：保留认领，按 RequestId 对账
        }
    }

    public async Task<RequestState> QueryRequestAsync(string requestId) =>
        (await QueryRequestsAsync(new[] { requestId }).ConfigureAwait(false))[requestId];

    /// <summary>yzc: 【章节12-Shk-策略模块】E-12：批量查询（内核一条查询消息、同一时刻的一致视图），执行器对账一拍只取一次数</summary>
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
    public Task<IReadOnlyList<JamReport>> TakeJamsAsync() => kernel.TakeJamsAsync();
    public Task<IReadOnlyList<SegmentStat>> DrainEvasionStatsAsync() => kernel.DrainEvasionStatsAsync();
    public Task SetOneWayAsync(IReadOnlyDictionary<int, bool> segments) => kernel.SetOneWayAsync(segments);
    public Task<int?> PickParkingAsync(int rmsId, int? goal, IReadOnlySet<int>? avoid, bool clearWay) => kernel.PickParkingAsync(rmsId, goal, avoid, clearWay);

    public Task<bool> CancelRequestAsync(string requestId) => kernel.CancelRequestAsync(requestId);

    // shk：【P0-A】内核实例即场地，siteId 不再参与 fence 键
    public async Task<ClaimCloseState> CloseClaimAsync(string siteId, string jobId, long claimVersion) =>
        await kernel.CloseClaimAsync(jobId, claimVersion).ConfigureAwait(false) ? ClaimCloseState.Closed : ClaimCloseState.Closing;

    /// <summary>shk：【P0-A】策略用途 → 内核来源（内核不依赖策略层枚举）</summary>
    private static MoveAuthority AuthorityOf(DispatchPurpose p) => p switch
    {
        DispatchPurpose.Charging => MoveAuthority.Charging,
        DispatchPurpose.Manual => MoveAuthority.Manual,
        DispatchPurpose.Evasion => MoveAuthority.Evasion,
        _ => MoveAuthority.Business,   // JobEmpty / JobLoaded / Relocation / LayerRebalance
    };

    // yzc: payload 按值比较（PoseGoal 内含列表，record 默认是引用相等），用规范 JSON 判同；shk：【P0-A】改传摘要，由内核账本比对
    private static string PayloadHash(MoveRequest r) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(r))));

    /// <summary>shk：把内核提交结果映射为网关结果（纯函数）；InProgress（同号请求正在规划）按结果未知、按请求号对账</summary>
    private static SubmitOutcome Classify(MoveResult res)
    {
        if (res.Outcome is CommitOutcome.DispatchUnknown or CommitOutcome.PersistFailed or CommitOutcome.InProgress)
            return new SubmitOutcome(SubmitStatus.Unknown, $"{res.Outcome}：{res.Message}");
        string msg = res.FailReason == RouteFailReason.None ? res.Message : $"{res.FailReason} {res.Message}";
        if (res.Accepted && !res.Queued) return new SubmitOutcome(SubmitStatus.Accepted, res.Message);
        if (res.Queued) return new SubmitOutcome(SubmitStatus.Queued, msg);
        return new SubmitOutcome(SubmitStatus.Rejected, msg, res.FailReason == RouteFailReason.NoPath, res.BlockedBy);
    }

    /// <summary>
    /// shk：【P0-A】内核事实 → 请求状态：确定拒绝 / 唯一出口结局优先（权威终态）；规划途中按已受理（已撤销则收尾中）；
    /// shk：其余交给 RequestProgressRules.Classify 按车辆视图判（仍被槽位持有 → 受理 / 排队 / 收尾中；墓碑；都没有 → Ended / NotFound 兜底）
    /// </summary>
    private static RequestState StateOf(KernelRequestStatus s)
    {
        if (!s.Known) return RequestState.NotFound;
        if (s.State == MoveRequestState.Rejected) return RequestState.Rejected;
        if (s.Outcome is RequestOutcome o)
            return o switch
            {
                RequestOutcome.Completed => RequestState.Completed,
                RequestOutcome.Rejected => RequestState.Rejected,
                RequestOutcome.Cancelled or RequestOutcome.Superseded => RequestState.Cancelled,
                RequestOutcome.Failed or RequestOutcome.Unreachable => RequestState.Failed,
                _ => RequestState.Ended,
            };
        if (s.Planning) return s.CancelRequested ? RequestState.Closing : RequestState.Accepted;
        return RequestProgressRules.Classify(null, s.Vehicle, s.RequestId, s.CancelRequested);
    }
}
