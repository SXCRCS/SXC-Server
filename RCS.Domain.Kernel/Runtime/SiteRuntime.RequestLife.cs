using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;


// 业务请求生命周期唯一出口。
// 请求挂在三个执行槽上：活跃路线 Route.Job、排队 Pending、退让续程 Continuation；进展记账 ReqProgress 只是记账，不算执行槽。
// · 各写入点只"声明"结局（DeclareEnd：完成 / 失败 / 拒绝 / 已取消 / 不可达 / 被覆盖），不直接发事件；
// · 每次内核操作收尾（Run / 事件处理之后）由 SweepRequests 统一比对：上次持有、本次已不在任何执行槽的请求 → EndRequest（唯一出口）：
// 清记账、记墓碑、发 RequestEnded；没有声明的按 Dropped 出口并发 Critical（实现缺陷，以后新增写入点漏声明也不会静默）；
// · 同一次操作里先离开又回到槽里（失败后自动重排、续程接上）不算结束，声明随操作收尾丢弃。
public sealed partial class SiteRuntime {

    /// <summary>
    /// 门锁内每次操作（写入口 / 上行事件 / 许可问询）的收尾：先处理收件箱；有车刚停下来等就当场处理堵车；再做请求清扫，有改动的开始写库（已关闭实例不做）。
    /// 当场写成、又把等着的发出去的（内存库重试成功），再收一遍尾
    /// </summary>
    private async Task FinishOperationAsync(bool query) {
        bool again;
        do {
            await DrainInboxAsync().ConfigureAwait(false);
            if (!query && !_disposed && _jams.AnyNewlyWaiting()) {
                _depth++;
                try { await _guard.RunAsync("处理堵车", null, _jams.ResolveAsync).ConfigureAwait(false); }   // 多半是别的车的事，出错不算到这次操作头上，下一拍再试
                finally { _depth--; }
                await DrainInboxAsync().ConfigureAwait(false);
            }
            if (_disposed) return;
            _requests.SweepRequests();
            _depth++;
            try { again = await _saves.FlushAsync().ConfigureAwait(false); }
            finally { _depth--; }
        } while (again);
    }

    // ==================== 请求撤销 / 认领关闭 / 按请求号查询 ====================
    // 各是一条内核消息：判定与动作在同一时刻完成，只取消持有该请求 / 认领的槽位，不误伤同车其它请求

    /// <summary>撤销单个请求（写消息）：账本记撤销 → 规划途中由第③段作废；在槽位上 → 只取消持有它的槽位。账本里没有返回 false</summary>
    public Task<bool> CancelRequestAsync(string requestId) => RunAsync(() => CancelRequestCoreAsync(requestId), requestId, "CancelRequest");

    /// <summary>关闭认领（写消息）：先记 fence，再取消持有该认领的槽位；fence 写进库、全部收尾返回 true，否则 false（稍后重调）</summary>
    public Task<bool> CloseClaimAsync(string jobId, long claimVersion) =>
        RunAsync(() => CloseClaimCoreAsync(jobId, claimVersion), (jobId, claimVersion), "CloseClaim");

    /// <summary>关闭认领，关闭记录还在写库的等写完再看一次；还有车拿着它的返回 false</summary>
    public async Task<bool> CloseClaimSavedAsync(string jobId, long claimVersion) =>
        await CloseClaimAsync(jobId, claimVersion).ConfigureAwait(false) || await SavedAsync(null).ConfigureAwait(false) && await CloseClaimAsync(jobId, claimVersion).ConfigureAwait(false);

    /// <summary>补关没人用的认领（写消息）：没有关闭记录的、关了但请求没结束的；active = 没结束的作业现在用的认领。车上还拿着的不动。返回补关了几个</summary>
    public Task<int> CloseStaleClaimsAsync(IReadOnlyCollection<(string JobId, long ClaimVersion)> active) => RunAsync(async () => {
        var stale = _requests.OpenClaims().Where(c => !active.Contains(c) && !_requests.ClaimHeld(c.JobId, c.ClaimVersion)).ToList();
        foreach (var (job, cv) in stale) await CloseClaimCoreAsync(job, cv).ConfigureAwait(false);
        return stale.Count;
    }, active, "CloseStaleClaims");

    /// <summary>按请求号批量查询（查询消息：排在它前面的输入全部生效后的一致视图；循环上 / 已关闭时直接构造）</summary>
    public Task<IReadOnlyDictionary<string, KernelRequestStatus>> QueryRequestsAsync(IReadOnlyCollection<string> requestIds) {
        var ids = requestIds.ToList();
        return ReadAsync(() => BuildRequestStatus(ids), "QueryRequests");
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
        _requests.CloseFence(jobId, claimVersion);   // 先记 fence：此后该认领任何新段在准入处被拦下
        _requests.MarkCancelClaim(jobId, claimVersion);
        foreach (var v in _vehicles.Values.ToList()) await CancelSlotsAsync(v, j => RequestTracker.IsClaim(j, jobId, claimVersion), "认领关闭").ConfigureAwait(false);
        return _requests.TrySettle(jobId, claimVersion);
    }

    /// <summary>
    /// 取消本车持有指定请求 / 认领的槽位（续程 → 排队 → 路线），其它槽位不动。写入点与声明同人工 CancelRoute：
    /// 续程 / 排队里的请求当场声明"已取消"；路线上的请求经取消属性唯一入口发取消，等路线终态再由唯一出口结束
    /// </summary>
    private async Task CancelSlotsAsync(VehicleRuntime v, Func<JobContext?, bool> match, string detail) {
        // 车在层间线、轿厢里：先不动。撤销已经记在账本里，开出来以后由 RunHeldCancelsAsync 执行
        if (_lifts.CancelWaits(v) && match(v.Route?.Job ?? v.Pending?.Job ?? v.Continuation?.Job)) return;
        if (v.Continuation is { } c && match(c.Job)) {
            RequestTracker.DeclareEnd(v, c.Job.RequestId, RequestOutcome.Cancelled, null, detail);
            _requests.ClearContinuation(v, detail);
        }
        if (v.Pending is { } p && match(p.Job)) {
            RequestTracker.DeclareEnd(v, p.Job.RequestId, RequestOutcome.Cancelled, null, detail);
            _requests.SetPending(v, null);
        }
        if (v.Route is { } r && match(r.Job) && !v.CancelRequested) {
            // 收尾中的路线也要打取消属性（只是不再通知适配层，它已在停车）：否则停稳证据合法化时按"未取消"把已撤销的请求重新排队
            bool closing = v.IsClosing;
            const CancelMode mode = CancelMode.FinishCurrentSegment;
            await _routes.RequestRouteCancelAsync(v, mode, RouteStateCause.ManualCancel, $"{detail}（{mode}）", notifyAdapter: !closing).ConfigureAwait(false);
            Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"{detail}：取消车{v.RmsId} 的路线 {r.RouteId}（{mode}）");
        }
        // 进展记账只剩已离开全部槽位的请求 → 一并结束（同人工取消）
        if (v.ReqProgress is { } q && !RequestTracker.SlotRequestIds(v).Contains(q.RequestId))
            _requests.SetReqProgress(v, null);
    }

    /// <summary>补做当时因为车在层间线、轿厢里没执行的取消：车开出来了，就取消它身上已经撤销的请求（重启后也接着做）</summary>
    private async Task RunHeldCancelsAsync() {
        foreach (var v in _vehicles.Values.Where(v => v.Route is not null && !v.CancelRequested && !v.AwaitsIdle && !_lifts.CancelWaits(v)).ToList())
            if (v.Route?.Job is { RequestId: string rid } job && _requests.Revoked(rid, job) is string why)
                await _guard.RunAsync("补做取消", v.RmsId, () => CancelSlotsAsync(v, j => j?.RequestId == rid, why)).ConfigureAwait(false);
    }

    private IReadOnlyDictionary<string, KernelRequestStatus> BuildRequestStatus(IReadOnlyList<string> ids) {
        var views = new Dictionary<int, VehicleView>();
        var res = new Dictionary<string, KernelRequestStatus>(StringComparer.Ordinal);
        foreach (var id in ids) {
            if (res.ContainsKey(id)) continue;
            if (_requests.LedgerOf(id) is not { } r) {
                // 账本行缺失（异步写丢失后重启 / 已收尾认领被移出内存），但车上仍持有或墓碑命中：按车辆事实作答，不报 NotFound（否则执行器会把正在跑的请求当成未提交）
                var holder = _vehicles.Values.FirstOrDefault(x => RequestTracker.HeldRequestGoal(x, id).Held
                                                              || x.LastCompletedRequestId == id || x.LastEndedRequestId == id);
                res[id] = holder == null
                    ? new KernelRequestStatus(id, false, MoveRequestState.Admitted, null, null, null, null, false, false, null)
                    : new KernelRequestStatus(id, true, MoveRequestState.Admitted, null, null, null, null, false, false,
                                              views.TryGetValue(holder.RmsId, out var hv) ? hv : (views[holder.RmsId] = ViewOf(holder)), Saving(holder, id));
                continue;
            }
            VehicleView? view = null;
            if (_vehicles.TryGetValue(r.RmsId, out var v) && !views.TryGetValue(r.RmsId, out view)) views[r.RmsId] = view = ViewOf(v);
            res[id] = new KernelRequestStatus(id, true, r.State, r.Reason, r.Outcome, r.RouteId, r.Detail, r.CancelRequested, _requests.IsPlanning(id), view, v is not null && Saving(v, id));
        }
        return res;
    }

    /// <summary>这个请求刚接下、或刚结束，还没写进库</summary>
    private static bool Saving(VehicleRuntime v, string id) => RequestTracker.HeldRequestGoal(v, id).Held ? !v.RequestSaved(id)
        : v.LastEndedRequestId == id && v.Saved?.LastEndedRequestId != id;
}
