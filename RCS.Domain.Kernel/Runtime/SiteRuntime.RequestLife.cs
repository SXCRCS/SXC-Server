// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.RequestLife.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节12-Shk-策略模块】E-13 业务请求生命周期唯一出口（设计方案 v0.7E §10.6 / §12.5）。
// yzc: 请求挂在三个执行槽上：活跃路线 Route.Job、排队 Pending、退让续程 Continuation；进展记账 ReqProgress 只是记账，不算执行槽。
// yzc: · 各写入点只"声明"结局（DeclareEnd：完成 / 失败 / 拒绝 / 已取消 / 不可达 / 被覆盖），不直接发事件；
// yzc: · 每次内核操作收尾（Run / 事件处理之后）由 SweepRequests 统一比对：上次持有、本次已不在任何执行槽的请求 → EndRequest（唯一出口）：
// yzc:   清记账、记墓碑、发 RequestEnded；没有声明的按 Dropped 出口并发 Critical（实现缺陷，以后新增写入点漏声明也不会静默）；
// yzc: · 同一次操作里先离开又回到槽里（失败后自动重排、续程接上）不算结束，声明随操作收尾丢弃。
public sealed partial class SiteRuntime {

    /// <summary>yzc: 【章节12-Shk-策略模块】门锁内每次操作（写入口 / 上行事件 / 许可问询）的收尾：先处理收件箱，再做请求清扫（已关闭实例不做）</summary>
    private void FinishOperation() {
        DrainInbox();
        if (!_disposed) SweepRequests();
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】本车执行槽当前持有的请求号（路线 / 排队 / 续程；不含进展记账）</summary>
    private static IEnumerable<string> SlotRequestIds(VehicleRuntime v) {
        if (v.Route?.Job?.RequestId is string a) yield return a;
        if (v.Pending?.Job.RequestId is string b) yield return b;
        if (v.Continuation?.Job.RequestId is string c) yield return c;
    }

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】写入点声明结局（只在请求真的离开全部执行槽时生效；同一操作内先声明者优先，
    /// yzc: 故"完成"在 FinishRequest 里先声明，FinishRoute 的路线终态声明不会覆盖它）
    /// </summary>
    private static void DeclareEnd(VehicleRuntime v, string? requestId, RequestOutcome outcome, string? routeId, string detail) {
        if (requestId != null) v.EndHints.TryAdd(requestId, (outcome, routeId, detail));
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】给本车当前全部执行槽里的请求声明同一结局（人工取消 / 人工登记用；仍留在槽里的声明会被丢弃）</summary>
    private static void DeclareEndAll(VehicleRuntime v, RequestOutcome outcome, string detail) {
        foreach (var rid in SlotRequestIds(v).ToList()) DeclareEnd(v, rid, outcome, v.Route?.Job?.RequestId == rid ? v.Route.RouteId : null, detail);
    }

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】内核操作收尾的请求清扫（门锁内调用）：离开全部执行槽的请求 → 唯一出口；
    /// yzc: 只剩进展记账的请求（旧数据 / 漏清）同样视为结束。清扫自身异常只告警，不影响操作结果
    /// </summary>
    private void SweepRequests() {
        foreach (var v in _vehicles.Values) {
            if (v.HeldRequests.Count == 0 && v.EndHints.Count == 0 && v.ReqProgress == null && v.Route == null && v.Pending == null && v.Continuation == null)
                continue;
            var now = SlotRequestIds(v).ToHashSet(StringComparer.Ordinal);
            var ended = v.HeldRequests.Where(r => !now.Contains(r)).ToList();
            if (v.ReqProgress?.RequestId is string pr && !now.Contains(pr) && !ended.Contains(pr)) ended.Add(pr);
            foreach (var rid in ended) {
                try {
                    if (v.EndHints.TryGetValue(rid, out var h)) EndRequest(v, rid, h.Outcome, h.RouteId, h.Detail);
                    else EndRequest(v, rid, RequestOutcome.Dropped, null, "请求离开全部执行槽，但没有写入点声明结局");
                } catch (Exception ex) {
                    Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId, $"车{v.RmsId} 请求 {rid} 结束处理异常（已隔离）：{ex.Message}");
                }
            }
            v.HeldRequests.Clear();
            v.HeldRequests.UnionWith(now);
            v.EndHints.Clear();
        }
    }

    /// <summary>
    /// yzc: 【章节12-Shk-策略模块】E-13 请求结束的唯一出口：清该请求的进展记账（同步落库）、完成时记 LastCompletedRequestId、记墓碑、发 RequestEnded。
    /// yzc: Dropped（无声明）另发 Critical：这是实现缺陷的证据
    /// </summary>
    private void EndRequest(VehicleRuntime v, string requestId, RequestOutcome outcome, string? routeId, string detail) {
        if (v.ReqProgress?.RequestId == requestId) SetReqProgress(v, null);
        if (outcome == RequestOutcome.Completed) v.LastCompletedRequestId = requestId;
        v.LastEndedRequestId = requestId;
        v.LastEndedOutcome = outcome;
        // shk：请求墓碑落库（缺口 G-4）：重启后据此还原，同号再提交仍确定拒绝（已结束未完成）或幂等返回（已完成），不会被当成新请求重新执行。
        // shk：同步写；失败只告警不冻结——墓碑丢失只影响"重启后同号重复提交"的识别，不影响占用安全（写权被接管时 WaitStore 已转 fail-closed）【v0.4 §4.3】
        try { WaitStore(SaveVehicleTask(v, VehicleWriteKind.RequestEnded), "请求墓碑"); }   // shk：线 B：墓碑已在内存，随整行快照写【迁移方案§2.3.8】
        catch (Exception ex) {
            Raise(AlarmLevel.Warning, AlarmKind.InvariantViolated, v.RmsId, $"车{v.RmsId} 请求 {requestId} 墓碑落库失败（{ex.Message}），重启后同号再提交可能被当成新请求");
        }
        _changeVersion++;
        if (outcome == RequestOutcome.Dropped)
            Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId,
                  $"车{v.RmsId} 请求 {requestId} 离开全部执行槽却没有声明结局（实现缺陷，按 Dropped 结束，请排查新增的写入点）");
        Audit((seq, tick, utc) => new RequestEnded(seq, tick, utc, v.RmsId, requestId, outcome, routeId, detail));
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】验收入口：不声明结局直接清掉排队槽（模拟"新增写入点漏声明"），检验兜底清扫按 Dropped 出口</summary>
    internal void DropPendingSilentlyForAcceptance(int rmsId) => Run(() => {
        if (_vehicles.TryGetValue(rmsId, out var v) && v.Pending != null) SetPending(v, null);
    });
}
