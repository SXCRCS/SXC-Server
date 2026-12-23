using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.RequestLife.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节12-Shk-策略模块】E-13 业务请求生命周期唯一出口（设计方案 v0.7E §10.6 / §12.5）。
// yzc: 请求挂在三个执行槽上：活跃路线 Route.Job、排队 Pending、退让续程 Continuation；进展记账 ReqProgress 只是记账，不算执行槽。
// yzc: · 各写入点只"声明"结局（DeclareEnd：完成 / 失败 / 拒绝 / 已取消 / 不可达 / 被覆盖），不直接发事件；
// yzc: · 每次内核操作收尾（Run / 事件处理之后）由 SweepRequests 统一比对：上次持有、本次已不在任何执行槽的请求 → EndRequest（唯一出口）：
// yzc:   清记账、记墓碑、发 RequestEnded；没有声明的按 Dropped 出口并发 Critical（实现缺陷，以后新增写入点漏声明也不会静默）；
// yzc: · 同一次操作里先离开又回到槽里（失败后自动重排、续程接上）不算结束，声明随操作收尾丢弃。
public sealed partial class SiteRuntime {

    /// <summary>yzc: 【章节12-Shk-策略模块】门锁内每次操作（写入口 / 上行事件 / 许可问询）的收尾：先处理收件箱；有车刚停下来等就当场处理堵车；再做请求清扫（已关闭实例不做）</summary>
    private async Task FinishOperationAsync(bool query) {
        await DrainInboxAsync().ConfigureAwait(false);
        if (!query && !_disposed && _jams.AnyNewlyWaiting()) {
            _depth++;
            try { await _jams.ResolveAsync().ConfigureAwait(false); }
            finally { _depth--; }
            await DrainInboxAsync().ConfigureAwait(false);
        }
        if (!_disposed) await _requests.SweepRequestsAsync().ConfigureAwait(false);
    }

    // ==================== 【P0-A】请求撤销 / 认领关闭 / 按请求号查询 ====================
    // shk：原网关 KernelMoveGateway 在单写者外用"快照 + 锁 + 锁外 ManualAsync(CancelRoute)"拼出来的三个入口，改为各一条内核消息：
    // shk：判定与动作在同一时刻完成，没有锁外补发，也不会因为整车取消误伤同车其它请求（只取消持有该请求 / 认领的槽位）

    /// <summary>shk：【P0-A】撤销单个请求（写消息）：账本记撤销 → 规划途中由第③段作废；在槽位上 → 只取消持有它的槽位。账本里没有返回 false</summary>
    public Task<bool> CancelRequestAsync(string requestId) => RunAsync(() => CancelRequestCoreAsync(requestId), requestId, "CancelRequest");

    /// <summary>shk：【P0-A】关闭认领（写消息）：先同步落 fence，再取消持有该认领的槽位；全部收尾返回 true，否则 false（取消中的路线等停稳证据，稍后重调）</summary>
    public Task<bool> CloseClaimAsync(string jobId, long claimVersion) =>
        RunAsync(() => CloseClaimCoreAsync(jobId, claimVersion), (jobId, claimVersion), "CloseClaim");

    /// <summary>shk：【P0-A】按请求号批量查询（查询消息：排在它前面的输入全部生效后的一致视图；循环上 / 已关闭时直接构造）</summary>
    public async Task<IReadOnlyDictionary<string, KernelRequestStatus>> QueryRequestsAsync(IReadOnlyCollection<string> requestIds) {
        var ids = requestIds.ToList();
        IReadOnlyDictionary<string, KernelRequestStatus> Read() => BuildRequestStatus(ids);
        if (OnLoop || _disposed) return Read();
        var (res, _) = await EnqueueAsync(KernelMessageKind.Query, "QueryRequests", null, () => Task.FromResult(Read()), onDisposed: Read).ConfigureAwait(false);
        return res;
    }

    private async Task<bool> CancelRequestCoreAsync(string requestId) {
        if (!_requests.MarkCancel(requestId, "已撤销")) return false;
        _state.ChangeVersion++;
        foreach (var v in _vehicles.Values.Where(v => RequestTracker.HeldRequestGoal(v, requestId).Held).ToList())
            await CancelSlotsAsync(v, j => j?.RequestId == requestId, "请求撤销").ConfigureAwait(false);
        return true;
    }

    private async Task<bool> CloseClaimCoreAsync(string jobId, long claimVersion) {
        _state.ChangeVersion++;
        bool fenced = await _requests.CloseFenceAsync(jobId, claimVersion).ConfigureAwait(false);   // shk：先落 fence：此后该认领任何新段在准入处被拦下
        _requests.MarkCancelClaim(jobId, claimVersion);
        bool Match(JobContext? j) => j != null && j.JobId == jobId && j.ClaimVersion == claimVersion;
        foreach (var v in _vehicles.Values.ToList()) await CancelSlotsAsync(v, Match, "认领关闭").ConfigureAwait(false);
        // shk：收尾判定：fence 已落库、该认领没有规划在途、没有任何车在任一槽位持有它（取消中的路线仍在槽上，等停稳证据后才算）
        bool settled = fenced && !_requests.ClaimPlanning(jobId, claimVersion)
                       && !_vehicles.Values.Any(v => Match(v.Route?.Job) || Match(v.Pending?.Job) || Match(v.Continuation?.Job));
        if (settled) _requests.ClaimSettled(jobId, claimVersion);
        return settled;
    }

    /// <summary>
    /// shk：【P0-A】取消本车持有指定请求 / 认领的槽位（续程 → 排队 → 路线），其它槽位不动。写入点与声明同人工 CancelRoute：
    /// shk：续程 / 排队里的请求当场声明"已取消"；路线上的请求经取消属性唯一入口发取消，等路线终态再由唯一出口结束
    /// </summary>
    private async Task CancelSlotsAsync(VehicleRuntime v, Func<JobContext?, bool> match, string detail) {
        // 车在层间线、轿厢里：先不动。撤销已经记在账本里，开出来以后由 RunHeldCancelsAsync 执行
        if (_lifts.CancelWaits(v) && match(v.Route?.Job ?? v.Pending?.Job ?? v.Continuation?.Job)) return;
        if (v.Continuation is { } c && match(c.Job)) {
            RequestTracker.DeclareEnd(v, c.Job.RequestId, RequestOutcome.Cancelled, null, detail);
            if (!await _requests.ClearContinuationAsync(v, detail).ConfigureAwait(false)) return;   // shk：落库失败（已告警）：不继续，关闭未收尾，调用方稍后重调
        }
        if (v.Pending is { } p && match(p.Job)) {
            RequestTracker.DeclareEnd(v, p.Job.RequestId, RequestOutcome.Cancelled, null, detail);
            await _requests.SetPendingAsync(v, null).ConfigureAwait(false);
        }
        if (v.Route is { } r && match(r.Job) && !v.CancelRequested) {
            // shk：收尾中的路线也要打取消属性（只是不再通知适配层，它已在停车）：否则停稳证据合法化时按"未取消"把已撤销的请求重新排队
            bool closing = v.IsClosing;
            var mode = (v.Model.Devices & DeviceCapabilities.InstantStop) != 0 ? CancelMode.Immediate : CancelMode.FinishCurrentSegment;
            await _routes.RequestRouteCancelAsync(v, mode, RouteStateCause.ManualCancel, $"{detail}（{mode}）", notifyAdapter: !closing).ConfigureAwait(false);
            Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"{detail}：取消车{v.RmsId} 的路线 {r.RouteId}（{mode}）");
        }
        // shk：进展记账只剩已离开全部槽位的请求 → 一并结束（同人工取消）
        if (v.ReqProgress is { } q && !RequestTracker.SlotRequestIds(v).Contains(q.RequestId))
            await _requests.SetReqProgressAsync(v, null).ConfigureAwait(false);
    }

    /// <summary>补做当时因为车在层间线、轿厢里没执行的取消：车开出来了，就取消它身上已经撤销的请求（重启后也接着做）</summary>
    private async Task RunHeldCancelsAsync() {
        foreach (var v in _vehicles.Values.Where(v => v.Route is not null && !v.CancelRequested && !v.AwaitsIdle && !_lifts.CancelWaits(v)).ToList())
            if (v.Route!.Job is { RequestId: string rid } job && _requests.Revoked(rid, job) is string why)
                await CancelSlotsAsync(v, j => j?.RequestId == rid, why).ConfigureAwait(false);
    }

    private IReadOnlyDictionary<string, KernelRequestStatus> BuildRequestStatus(IReadOnlyList<string> ids) {
        var views = new Dictionary<int, VehicleView>();
        var res = new Dictionary<string, KernelRequestStatus>(StringComparer.Ordinal);
        foreach (var id in ids) {
            if (res.ContainsKey(id)) continue;
            if (_requests.LedgerOf(id) is not { } r) {
                // shk：账本行缺失（异步写丢失后重启 / 已收尾认领被移出内存），但车上仍持有或墓碑命中：按车辆事实作答，不报 NotFound（否则执行器会把正在跑的请求当成未提交）
                var holder = _vehicles.Values.FirstOrDefault(x => RequestTracker.HeldRequestGoal(x, id).Held
                                                              || x.LastCompletedRequestId == id || x.LastEndedRequestId == id);
                res[id] = holder == null
                    ? new KernelRequestStatus(id, false, MoveRequestState.Admitted, null, null, null, null, false, false, null)
                    : new KernelRequestStatus(id, true, MoveRequestState.Admitted, null, null, null, null, false, false,
                                              views.TryGetValue(holder.RmsId, out var hv) ? hv : (views[holder.RmsId] = ViewOf(holder)));
                continue;
            }
            VehicleView? view = null;
            if (_vehicles.TryGetValue(r.RmsId, out var v) && !views.TryGetValue(r.RmsId, out view)) views[r.RmsId] = view = ViewOf(v);
            res[id] = new KernelRequestStatus(id, true, r.State, r.Reason, r.Outcome, r.RouteId, r.Detail, r.CancelRequested, _requests.IsPlanning(id), view);
        }
        return res;
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】验收入口：不声明结局直接清掉排队槽（模拟"新增写入点漏声明"），检验兜底清扫按 Dropped 出口</summary>
    internal Task DropPendingSilentlyForAcceptanceAsync(int rmsId) => RunAsync(async () => {
        if (_vehicles.TryGetValue(rmsId, out var v) && v.Pending != null) await _requests.SetPendingAsync(v, null).ConfigureAwait(false);
    }, name: "DropPendingSilentlyForAcceptance");
}
