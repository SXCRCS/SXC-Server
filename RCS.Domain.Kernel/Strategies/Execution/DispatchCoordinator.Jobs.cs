using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Vehicles;

namespace Kean.Domain.Kernel.Strategies.Execution;

/// <summary>作业的取放确认、取消、收尾、对账，重启恢复和人工操作</summary>
public sealed partial class DispatchCoordinator
{
    /// <summary>重启对账入口（串行化包装，逻辑见 RecoverCoreAsync）</summary>
    public async Task<IReadOnlyList<string>> RecoverAsync(int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await RecoverCoreAsync(now).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>业务确认取货入口（控制器线程调用，串行化包装）</summary>
    public async Task<SubmitOutcome> ConfirmPickupAsync(string jobId, int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { return await ConfirmPickupCoreAsync(jobId, now).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>业务确认放货入口（控制器线程调用，串行化包装）</summary>
    public async Task ConfirmDropoffAsync(string jobId, int now)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try { await ConfirmDropoffCoreAsync(jobId, now).ConfigureAwait(false); }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    /// <summary>
    /// 业务取消 / 改车入口（业务桥接、人工命令调用，串行化包装）：reassign = false 取消，true 改车（放回待派重新选车）。
    /// 作用逻辑：未认领 → 直接作废（改车无事可做）；已认领未取货（段 1，含排队 / 待人工 / 关闭中）→ 撤销本段请求 + 关闭认领，
    /// 认领 Closed 后取消的作废、改车的回池（Closed 可能要等停稳证据，期间返回 Closing，调用方可重复调用，幂等）；
    /// 已取货载货中（段 2）→ 只拒绝，作业照常送货；业务行已经写成取消 / 改车的，由业务桥接转人工
    /// </summary>
    public async Task<CancelJobResult> CancelJobAsync(string jobId, int now, bool reassign, string reason)
    {
        await _sync.WaitAsync().ConfigureAwait(false);
        try
        {
            // 充电作业：电量低于低电量线时取消，车会停在半路。已经转人工的除外（车本来就停着，要能清掉）
            if (_store.Get(jobId) is { Kind: IntentKind.Charging, ClaimedBy: int rms, Status: not JobStatus.ManualRequired } j && JobRules.IsActive(j.Status) && _charging.LowSoc(rms) is { } low)
                return new CancelJobResult(CancelJobState.Rejected, $"{low}，不能取消充电");
            return await CancelJobCoreAsync(jobId, now, reassign, reason).ConfigureAwait(false);
        }
        finally { TrimDiagnostics(); _sync.Release(); }
    }

    // 取消中的作业（作业号 → 原因）：关闭认领完成回池后再作废；只在内存，重启丢失由调用方（桥接每轮复核业务行）再次取消兜底
    private readonly Dictionary<string, string> _cancelPending = new(StringComparer.Ordinal);

    /// <summary>CancelJob 的实现（已在执行器信号量内）</summary>
    internal async Task<CancelJobResult> CancelJobCoreAsync(string jobId, int now, bool reassign, string reason)
    {
        if (_stop.IsCancellationRequested) return new CancelJobResult(CancelJobState.Rejected, "调度内核正在停止");
        var j = _store.Get(jobId);
        if (j is null) return new CancelJobResult(CancelJobState.Rejected, "作业不存在");
        string what = reassign ? "改车" : "取消";
        switch (j.Status)
        {
            case JobStatus.Completed:
                return new CancelJobResult(CancelJobState.Rejected, "作业已完成");
            case JobStatus.Cancelled:
                return new CancelJobResult(CancelJobState.Cancelled, "作业已作废");
            case JobStatus.New:
                if (reassign) return new CancelJobResult(CancelJobState.Cancelled, "作业未认领，无需改车");
                _cancelPending.Remove(jobId);
                if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.New, JobStatus.Cancelled, now).ConfigureAwait(false))
                    return new CancelJobResult(CancelJobState.Closing, "作业状态刚变化，下一拍重试");
                IsDirty = true;
                AddAlarm($"[{now}] {jobId} 业务{what}：未认领，已作废（{reason}）");
                return new CancelJobResult(CancelJobState.Cancelled, "未认领，已作废");
        }
        // 已与车解绑的待人工作业（货不在车上）：没有车、没有路线要收，业务取消即作废
        if (j.Status == JobStatus.ManualRequired && j.ClaimedBy is null && !reassign)
        {
            if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.ManualRequired, JobStatus.Cancelled, now).ConfigureAwait(false))
                return new CancelJobResult(CancelJobState.Closing, "作业状态刚变化，下一拍重试");
            AddAlarm($"[{now}] {jobId} 业务取消：作业已与车解绑，已作废（{reason}）");
            return new CancelJobResult(CancelJobState.Cancelled, "已与车解绑，已作废");
        }
        // 载货中（已取货 / 段 2）不能放弃：只拒绝，不改作业状态
        if (j.Status == JobStatus.PickedUp || (j.Kind == IntentKind.Transport && j.Segment == 2))
            return new CancelJobResult(CancelJobState.Rejected, j.Status == JobStatus.ManualRequired ? $"货在车上，不能{what}，请先核对货物、确认解绑" : $"货在车上，不能{what}，作业继续送货");
        // 取货指令已经下发：货可能已在车上，不能撤销认领
        if (j.ClaimedBy is not null && await PickupSentAsync(j).ConfigureAwait(false))
            return new CancelJobResult(CancelJobState.Rejected, j.Status == JobStatus.ManualRequired ? "取货结果要人工核对，请先确认解绑再" + what : "正在取货，取完货再处理" + what);
        if (reassign) _cancelPending.Remove(jobId); else _cancelPending[jobId] = reason;
        if (j.Status != JobStatus.Closing && j.RequestId is not null) await _gateway.CancelRequestAsync(j.RequestId).ConfigureAwait(false);
        bool released = await CloseAndReleaseAsync(jobId, j.ClaimVersion, now, $"业务{what}：{reason}").ConfigureAwait(false);
        if (released) IsDirty = true;   // 还在收尾时没有新车 / 新单可派，不触发派车轮（桥接会反复重试取消）
        if (!released) return new CancelJobResult(CancelJobState.Closing, "正在撤销请求、关闭认领");
        // CloseAndRelease 回池时已按取消名单作废
        return _store.Get(jobId)?.Status == JobStatus.Cancelled
            ? new CancelJobResult(CancelJobState.Cancelled, "已撤销并作废")
            : new CancelJobResult(CancelJobState.Cancelled, reassign ? "已关闭认领回池，重新选车" : "已关闭认领");
    }

    /// <summary>回池之后：若该作业在取消中，把 New 作废（改车的不在名单里，留在池中重新选车）；返回是否作废</summary>
    private async Task<bool> FinishPendingCancelAsync(string jobId, int now)
    {
        if (!_cancelPending.Remove(jobId, out var why)) return false;
        var j = _store.Get(jobId);
        if (j is null || j.Status != JobStatus.New) return j?.Status == JobStatus.Cancelled;
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.New, JobStatus.Cancelled, now).ConfigureAwait(false)) return false;
        AddAlarm($"[{now}] {jobId} 业务取消：已撤销请求、关闭认领并作废（{why}）");
        return true;
    }

    internal async Task<bool> CloseAndReleaseAsync(string jobId, long cv, int now, string reason)
    {
        var st = await _gateway.CloseClaimAsync(_siteId, jobId, cv).ConfigureAwait(false);
        var job = _store.Get(jobId);
        if (job is null) return false;
        if (st == ClaimCloseState.Closed)
        {
            // 回池后若是业务取消中的作业，接着作废（排队超时 / 请求终止等路径回池时同样生效）
            if (await _store.ReleaseToPoolAsync(jobId, cv, now, reason).ConfigureAwait(false)) { await _charging.EndedAsync(job, false, now).ConfigureAwait(false); await FinishPendingCancelAsync(jobId, now).ConfigureAwait(false); return true; }
            // 载货作业（段 2 / 已取货）不能回池，转人工
            if (job.Segment == 2 || job.Status == JobStatus.PickedUp) await ToManualAsync(job, now, reason + "；载货作业不能回池").ConfigureAwait(false);
            return false;
        }
        if (job.Status != JobStatus.Closing && await _store.TransitionAsync(jobId, cv, job.Status, JobStatus.Closing, now).ConfigureAwait(false)) await _charging.EndedAsync(job, false, now).ConfigureAwait(false);
        return false;
    }

    /// <summary>转人工（保留认领与占用），同时清掉未知 / 失联计时，避免下一拍再次进入对账分支重复迁移、重复告警</summary>
    private async Task ToManualAsync(JobRecord j, int now, string why, bool alarm = true)
    {
        if (j.Status == JobStatus.ManualRequired) return;
        if (!await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, JobStatus.ManualRequired, now, x => { x.UnknownSinceTick = null; x.LostSinceTick = null; }).ConfigureAwait(false)) return;
        _holding.TryRemove(j.JobId, out _);
        AddAlarm($"[{now}] {j.JobId} {why}，转人工（保留认领与占用）");
        if (alarm) await ManualCheckAsync(j.ClaimedBy, $"作业 {j.JobId}（车 {j.ClaimedBy}）停在当前步骤，等人工处理：{why}").ConfigureAwait(false);
    }

    /// <summary>写报警记录；写不进去不影响调度</summary>
    internal async Task ManualCheckAsync(int? rms, string message)
    {
        if (OnManualCheck is null) return;
        try { await OnManualCheck(rms, message).ConfigureAwait(false); }
        catch (Exception ex) { AddAlarm($"报警记录没写上（{message}）：{ex.GetBaseException().Message}"); }
    }

    private static readonly TimeSpan FaultAlarmAfter = TimeSpan.FromMinutes(1);   // 连续出错多久报警；也是一张单两次报警的最短间隔
    private readonly Dictionary<string, JobFault> _faulted = new(StringComparer.Ordinal);   // 正在出错的作业、车（CarKeyPrefix + 车号）

    /// <summary>一张单的出错情况。一拍里会从几处处理同一张单，各步分开计时，一步成功不清别的步；全部好了整条删掉，以后能再报</summary>
    private sealed class JobFault
    {
        /// <summary>出错的步骤 → 从什么时候开始、最近一次、原因、这一拍试过没有</summary>
        public readonly Dictionary<string, (DateTime Since, DateTime Last, string Why, bool Tried)> Steps = new(StringComparer.Ordinal);
        public readonly HashSet<string> Told = new(StringComparer.Ordinal);   // 报过警的原因
        public DateTime ToldAt;
    }

    /// <summary>逐单处理时用：一张单出错只跳过它自己，下一拍再试，不拖住别的单和派车；同一步连续出错满 1 分钟报警。step = 正在做什么（报警里给人看）</summary>
    internal Task GuardAsync(JobRecord j, string step, Func<Task> work) => GuardAsync(j.JobId, j.ClaimedBy, $"作业 {j.JobId}", $"（车 {j.ClaimedBy}）", step, work);

    /// <summary>逐台车处理时用（充电、让位、调车），规则同上</summary>
    internal Task GuardCarAsync(int rms, string step, Func<Task> work) => GuardAsync(CarKeyPrefix + rms, rms, $"车 {rms}", " ", step, work);

    /// <summary>每拍的一大步：出错只跳过这一步，后面的照做，规则同上；返回做成没有</summary>
    private Task<bool> StepAsync(string step, Func<Task> work) => GuardAsync(CarKeyPrefix, null, "派车", "，", step, work);

    private async Task<bool> GuardAsync(string key, int? rms, string who, string car, string step, Func<Task> work)
    {
        try
        {
            await work().ConfigureAwait(false);
            if (_faulted.TryGetValue(key, out var ok) && ok.Steps.Remove(step) && ok.Steps.Count == 0) _faulted.Remove(key);
            return true;
        }
        catch (Exception ex)
        {
            string why = ex.GetBaseException().Message;
            var at = _nowUtc();
            if (!_faulted.TryGetValue(key, out var f)) _faulted[key] = f = new JobFault();
            bool again = f.Steps.TryGetValue(step, out var old);
            if (!again || old.Why != why) AddAlarm($"{who} 处理出错，先跳过，下一拍再试：{why}");   // 同一个原因只记一次日志
            var since = again ? old.Since : at;
            f.Steps[step] = (since, at, why, true);
            // 同一个原因只报一次；原因变了再报，但一分钟最多一条，免得原因来回变时刷屏
            if (at - since < FaultAlarmAfter || at - f.ToldAt < FaultAlarmAfter || !f.Told.Add(why)) return false;
            f.ToldAt = at;
            // 错误原文放最后：报警表只存 500 字，太长时截掉的是它的尾巴（系统日志里有全文）
            await ManualCheckAsync(rms, $"{who}{car}{step}时一直出错，从 {since.ToLocalTime():MM-dd HH:mm:ss} 开始，已持续 {(int)(at - since).TotalMinutes} 分钟，停在这一步。" +
                $"系统会一直自动重试，好了就接着做；请先按错误原因检查数据库、网络，一直不好就到现场核对车和货，再人工处理。错误原因：{why}").ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>每拍开头清理：作业已结束、已放回的不留；某一步上一拍没再做、离上次出错又满 1 分钟的，不算连续</summary>
    private void TrimFaults()
    {
        var at = _nowUtc();
        foreach (var (id, f) in _faulted.ToList())
        {
            foreach (var (step, s) in f.Steps.ToList())
                if (s.Tried || at - s.Last < FaultAlarmAfter) f.Steps[step] = s with { Tried = false };
                else f.Steps.Remove(step);
            if (f.Steps.Count == 0 || !id.StartsWith(CarKeyPrefix, StringComparison.Ordinal) && (_store.Get(id) is not { } j || !JobRules.IsActive(j.Status))) _faulted.Remove(id);
        }
    }

    // 正在发取放货指令的作业 → 认领版本。指令要过一会儿才记进台账，这期间也算已下发
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _serving = new(StringComparer.Ordinal);

    /// <summary>作业的取放货指令都从这里发：先核对作业没变（桥接手里的可能是旧的，作业刚被取消、放回），核对过就不许再取消、放回</summary>
    public async Task<VehicleServiceResult> ServeJobAsync(JobRecord j, Func<Task<VehicleServiceResult>> service)
    {
        bool same = await LockedAsync(() =>
        {
            bool ok = !_stop.IsCancellationRequested && _store.Get(j.JobId) is { } cur && (cur.Status, cur.Segment, cur.ClaimVersion) == (j.Status, j.Segment, j.ClaimVersion);
            if (ok) _serving[j.JobId] = j.ClaimVersion;
            return Task.FromResult(ok);
        }).ConfigureAwait(false);
        if (!same) return new VehicleServiceResult(false, "作业刚变化，不再下发");
        try { return await service().ConfigureAwait(false); }
        finally { _serving.TryRemove(j.JobId, out _); }
    }

    /// <summary>本次认领是否已下发过取货指令（结果不论）：下发过的不能自动退回排队</summary>
    private async Task<bool> PickupSentAsync(JobRecord j) =>
        j is { Kind: IntentKind.Transport, Segment: 1 } && (_serving.TryGetValue(j.JobId, out long cv) && cv == j.ClaimVersion
            || (await TasksOfJob(j.JobId).ConfigureAwait(false)).Any(t => t.IsServiceOf(DeviceTaskKind.PickUp, j.ClaimVersion)));

    /// <summary>
    /// 请求在内核侧确定不会再推进（拒绝 / 撤销 / 结束未完成）：段1 与充电关闭认领回池；
    /// 段1 已下发取货指令的、段2（载货）不放车：载货段核对得上就自动接着送，其余转人工
    /// </summary>
    private async Task SettleDeadRequestAsync(JobRecord j, int now, string why)
    {
        if (j.Segment == 2 || j.Status == JobStatus.PickedUp) { await SettleLoadedAsync(j, now, why).ConfigureAwait(false); return; }
        if (await PickupSentAsync(j).ConfigureAwait(false)) { await ToManualAsync(j, now, why + "；取货指令已下发，结果要人核对").ConfigureAwait(false); return; }
        if (await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, now, why).ConfigureAwait(false)) AddAlarm($"[{now}] {j.JobId} {why}，已关闭认领并回池");
        IsDirty = true;
    }

    /// <summary>
    /// 对账：排队的一直等到有路走，路被堵死由 ReleaseJamsAsync 放回；未知按 RequestId 查询，NotFound 同 ID 重发，
    ///      一直发到有回音，不转人工；Closing 继续关闭直到 Closed。
    ///      已下发（Dispatched / PickedUp）的请求在内核侧结束未完成或查不到，连着两次都这样就收尾；
    ///      ManualRequired / InService 等状态不按“结果未知”处理；重发后被确定拒绝的按拒绝收尾。
    /// 请求状态"事件为主、快照为辅"（一拍一次批量查询，网关一次取数一次拉事件）：
    ///      · 事件确认的终态（Failed / Rejected / Cancelled）当拍收尾，结束原因写进作业记录；
    ///      · Closing（收尾中 / 取消中）= 仍在途，等停稳证据，不计丢失；它说明内核已接收该请求，未知 / 排队分支按已接收处理；
    ///      · 只有快照推断的 Ended / NotFound 再确认一次。
    /// 认领到提交都在一次持锁里做完，所以对账时还停在 Claimed 的，就是中途出错或状态没写进库的：按"结果未知"对账。
    /// </summary>
    private async Task ReconcileAsync(int now)
    {
        var active = _store.All().Where(j => JobRules.IsActive(j.Status) && j.RequestId is not null).ToList();
        var states = await _gateway.QueryRequestsAsync(active.Where(j => j.Status != JobStatus.Closing).Select(j => j.RequestId!)).ConfigureAwait(false);
        foreach (var id in _requests.Keys.Except(active.Select(j => j.RequestId!)).ToList()) _requests.Remove(id);   // 作业不再用的请求不留，否则一直攒着
        TrimFaults();
        string Why(string rid, RequestState st) => _gateway.DescribeRequest(rid) is { } d ? $"{st}：{d}" : st.ToString();
        foreach (var j in active) await GuardAsync(j, "核对行走请求", () => ReconcileJobAsync(j)).ConfigureAwait(false);

        async Task ReconcileJobAsync(JobRecord j)
        {
            var rid = j.RequestId!;
            if (_holding.ContainsKey(j.JobId) && j.Status == JobStatus.PickedUp) return;   // 送货请求还没提交：在小黑屋等，见 RefreshWaitsAsync
            switch (j.Status)
            {
                case JobStatus.Closing:
                    if (await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false) == ClaimCloseState.Closed)
                    {
                        if (j.Segment == 2) await ToManualAsync(j, now, "载货作业关闭完成").ConfigureAwait(false);
                        // 回池后若是业务取消中的作业，接着作废（不再被重新派车）
                        else { if (await _store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, now, "关闭完成").ConfigureAwait(false)) await FinishPendingCancelAsync(j.JobId, now).ConfigureAwait(false); IsDirty = true; }
                    }
                    // 放回、取消到一半车断线或故障了，路线收不了尾：没取货的先放单，旧认领等车好了再关，不让单子陪着车等
                    else if (j is { Kind: IntentKind.Transport, Segment: 1, ClaimedBy: int rms } && _stuck.ContainsKey(rms) && !await PickupSentAsync(j).ConfigureAwait(false)
                        && await _store.ReleaseToPoolAsync(j.JobId, j.ClaimVersion, now, "车走不了，先放单").ConfigureAwait(false))
                    {
                        _closeLater.Add((rms, j.JobId, j.ClaimVersion, rid));
                        AddAlarm($"[{now}] {j.JobId} 收尾时车{rms} 走不了：没取货，先放回待派");
                        await FinishPendingCancelAsync(j.JobId, now).ConfigureAwait(false);
                        IsDirty = true;
                    }
                    break;
                case JobStatus.Queued:
                {
                    var st = states[rid];
                    if (st is RequestState.Accepted or RequestState.Completed or RequestState.Closing)
                        await _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.Queued, JobStatus.Dispatched, now).ConfigureAwait(false);
                    else if (RequestProgressRules.IsConfirmedEnd(st) || st == RequestState.Ended)
                        await SettleDeadRequestAsync(j, now, $"排队请求在内核侧已终止（{Why(rid, st)}）").ConfigureAwait(false);
                    break;
                }
                case JobStatus.Claimed when j.UnknownSinceTick is null:
                    await _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.Claimed, JobStatus.Claimed, now, x => x.UnknownSinceTick = now).ConfigureAwait(false);
                    break;
                case JobStatus.Claimed or JobStatus.Dispatched or JobStatus.PickedUp when j.UnknownSinceTick is int since:
                {
                    var st = states[rid];
                    if (st is RequestState.Accepted or RequestState.Completed or RequestState.Closing)
                    {
                        var to = j.Status == JobStatus.Claimed ? JobStatus.Dispatched : j.Status;
                        await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, to, now, x => x.UnknownSinceTick = null).ConfigureAwait(false);
                    }
                    else if (st == RequestState.Queued)
                    {
                        // 只有未下发的段1 转 Queued；已取货的段2 保持 PickedUp（只清未知），不进排队超时撤销
                        if (j.Status == JobStatus.Claimed)
                            await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, JobStatus.Queued, now, x => { x.UnknownSinceTick = null; x.QueuedSinceTick = now; }).ConfigureAwait(false);
                        else await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, j.Status, now, x => x.UnknownSinceTick = null).ConfigureAwait(false);
                    }
                    else if (RequestProgressRules.IsConfirmedEnd(st) || st == RequestState.Ended)
                        await SettleDeadRequestAsync(j, now, $"对账得到确定结果 {Why(rid, st)}").ConfigureAwait(false);
                    // 内核没收到：同号重发（幂等），直到有回音，多久都不转人工；重启后手里没有原请求的，按没提交收尾
                    else if (_requests.TryGetValue(rid, out var req)) await _gateway.SubmitAsync(req).ConfigureAwait(false);
                    else await SettleDeadRequestAsync(j, now, "认领后没有提交").ConfigureAwait(false);
                    break;
                }
                case JobStatus.Dispatched or JobStatus.PickedUp:
                {
                    var st = states[rid];
                    // 事件确认的终态当拍收尾（原因带路线终态与原因）
                    if (RequestProgressRules.IsConfirmedEnd(st))
                    {
                        await SettleDeadRequestAsync(j, now, $"已下发请求在内核侧已结束（{Why(rid, st)}）").ConfigureAwait(false);
                        break;
                    }
                    bool lost = st is RequestState.Ended or RequestState.NotFound;
                    if (!lost)
                    {
                        if (j.LostSinceTick is not null) await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, j.Status, now, x => x.LostSinceTick = null).ConfigureAwait(false);
                        break;
                    }
                    if (j.LostSinceTick is not int lostSince)
                    {
                        await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, j.Status, now, x => x.LostSinceTick = now).ConfigureAwait(false);
                        break;
                    }
                    // 连着两次都查不到就收尾：请求在内核里没有着落，不会自己再动
                    if (now > lostSince)
                        await SettleDeadRequestAsync(j, now, $"已下发请求在内核侧{(st == RequestState.Ended ? "已结束未完成" : $"状态 {st}")}").ConfigureAwait(false);
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 送货途中请求没了（多半是重启、掉线后车被重新登记）：上一条指令有完成记录、车停在它的终点、托板在上位 → 换新认领版本接着送（不看有货开关）；
    /// 有一样对不上就转人工，之后不再自动恢复。车还没报空闲（离线、指令还在走）时先等
    /// </summary>
    private async Task SettleLoadedAsync(JobRecord j, int now, string why)
    {
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        var v = ks.Vehicles.FirstOrDefault(x => x.RmsId == j.ClaimedBy);
        if (v is null || v.State is VehicleState.Fault or VehicleState.Maintenance)
        {
            await ToManualAsync(j, now, $"{why}；车{j.ClaimedBy} 故障或停用").ConfigureAwait(false);
            return;
        }
        if (!v.IdleConfirmed || !DispatchEligibility.IsIdle(v, ks.RunState)) return;
        if (await ReadyToMoveLoadedAsync(j, v, now, why).ConfigureAwait(false) != true) return;
        // 车能动了就马上再提交，不隔时间；认领还没关掉、又被拒的，下一拍再来
        if (await RestartSegmentAsync(j, now).ConfigureAwait(false) is null && !_refused.ContainsKey(j.JobId)) AddAlarm($"[{now}] {j.JobId} {why}；指令记录、位置、托板都对得上，车{v.RmsId} 自动接着送货");
    }

    /// <summary>载货停着的车能不能下发下一条：上一条指令有完成记录、车停在它的终点、托板在上位（不看有货开关）。true = 能；false = 对不上，已转人工；null = 指令还在走，先等</summary>
    private async Task<bool?> ReadyToMoveLoadedAsync(JobRecord j, VehicleView v, int now, string why)
    {
        var last = (await TasksOfJob(j.JobId).ConfigureAwait(false)).FirstOrDefault(t => t.Kind != DeviceTaskKind.Wait && t is not { Status: DeviceTaskStatus.Cancelled, WireTaskNo: null });   // 没发给过车的不算
        if (last is { Status: DeviceTaskStatus.Sent or DeviceTaskStatus.Accepted }) return null;
        string? bad = last is not { Status: DeviceTaskStatus.Completed } ? "上一条指令没有完成记录"
            : last.ToCell != v.LastConfirmed.CellIdx ? "车不在上一条指令的终点"
            : v.Carrying == false ? "车的托板不在上位"
            : null;
        if (bad is null) return true;
        await ToManualAsync(j, now, $"{why}；{bad}").ConfigureAwait(false);
        return false;
    }

    /// <summary>人工改终点：只改还没开始送的（待派车、驮着货等待、待人工）。返回不能改的原因，null = 已改</summary>
    public Task<string?> ChangeDropoffAsync(string jobId, PoseGoal goal, int now) => LockedAsync<string?>(async () =>
    {
        if (_store.Get(jobId) is not { Kind: IntentKind.Transport } j) return "作业不存在";
        if (j.Status is not (JobStatus.New or JobStatus.ManualRequired) && !(j.Status == JobStatus.PickedUp && _holding.ContainsKey(jobId))) return "作业正在执行，不能改终点";
        if (j.Dropoff.CellIdx == goal.CellIdx) return null;
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, j.Status, j.Status, now, x => x.Dropoff = goal).ConfigureAwait(false)) return "作业状态刚变化，请重试";
        IsDirty = true;
        AddAlarm($"[{now}] {jobId} 终点改为 {CodeOf(goal.CellIdx)}");
        return null;
    });

    /// <summary>这一格能不能当新终点：返回不能的原因，null = 能</summary>
    public async Task<string?> RejectNewDropoffAsync(JobRecord j, int cell)
    {
        if (_map.Cells[cell].Type != CellType.Cell) return "不是货位";
        if (_cfg.Layer.FreeParkingCells?.Values.Any(x => x.Contains(cell)) == true) return "是自由避让点，不能放货";
        if (j.Segment == 2 && _map.LayerOf(cell) != j.Dropoff.Layer) return "货已在车上，载货车不能换层，请选同一层的货位";
        if (cell == j.Dropoff.CellIdx) return "和现在的终点相同";
        if ((await _builder.CaptureAsync().ConfigureAwait(false)).LoadedCells?.Contains(cell) == true) return "已经有货";
        if (Volatile.Read(ref _planned)?.In.ContainsKey(cell) == true || _store.All().Any(x => x.JobId != j.JobId && x.Status is not (JobStatus.Completed or JobStatus.Cancelled) && x.Dropoff.CellIdx == cell)) return "已分配给别的入库任务";
        return null;
    }

    /// <summary>换新认领版本，同一台车重新提交当前段（段 1 = 到起点取货，段 2 = 送货）；旧请求、旧指令的结果从此不再作数。返回不能提交的原因，null = 已提交</summary>
    private async Task<string?> RestartSegmentAsync(JobRecord j, int now)
    {
        if (await _gateway.CloseClaimAsync(_siteId, j.JobId, j.ClaimVersion).ConfigureAwait(false) != ClaimCloseState.Closed) return "车的上一条路线还没收尾，请稍后再试";
        long cv = j.ClaimVersion + 1;
        string rid = JobRules.RequestIdOf(_siteId, j.JobId, j.Segment, cv);
        if (!await _store.TransitionAsync(j.JobId, j.ClaimVersion, j.Status, j.Segment == 2 ? JobStatus.PickedUp : JobStatus.Claimed, now, x =>
            { x.ClaimVersion = cv; x.RequestId = rid; x.QueuedSinceTick = null; x.UnknownSinceTick = null; x.LostSinceTick = null; }).ConfigureAwait(false))
            return "作业状态刚变化，请重试";
        var cur = _store.Get(j.JobId)!;
        if (cur.Segment == 2) { await SubmitLoadedAsync(cur, now).ConfigureAwait(false); return null; }
        var snap = await BuildAsync().ConfigureAwait(false);
        var o = await SubmitAsync(new MoveRequest(_siteId, rid, cur.ClaimedBy!.Value, cur.JobId, 1, cur.Pickup, cur.Priority, cur.OrderTimeUtc,
            DispatchPurpose.JobEmpty, cur.Abortable, cv, snap.BuildId, snap.ConfigVersion, snap.Vehicles.First(x => x.RmsId == cur.ClaimedBy).Generation,
            new RemainingIntentSpec(cur.Dropoff, MoveKind.DropOff, "段1取货后段2卸货")), now).ConfigureAwait(false);
        if (o.Status != SubmitStatus.Rejected) return null;
        await ToManualAsync(_store.Get(j.JobId)!, now, "重做取货被内核拒绝：" + o.Reason).ConfigureAwait(false);
        return "内核拒绝：" + o.Reason;
    }

    // 正在做人工原地取放货的车 → 做完的拍（没做完为 int.MaxValue）。内核看它一直是空闲的，要等做完后重新报了空闲、带没带货说清楚了才派，见 ReleaseIdleVehiclesAsync
    private readonly Dictionary<int, int> _byHand = new();

    /// <summary>人工原地取货 / 放货：和派车互斥，有作业的车不做，做的期间不派它</summary>
    public async Task<VehicleServiceResult> ServiceByHandAsync(int rms, Func<Task<VehicleServiceResult>> service)
    {
        string? busy = await LockedAsync(() =>
        {
            string? why = _store.All().FirstOrDefault(j => j.ClaimedBy == rms && JobRules.IsActive(j.Status)) is { } job ? $"车刚接了作业 {job.JobId}" : null;
            lock (_diagLock)
                if (_byHand.GetValueOrDefault(rms) == int.MaxValue) why = "车正在做上一次的原地取放货";
                else if (why is null) _byHand[rms] = int.MaxValue;
            return Task.FromResult(why);
        }).ConfigureAwait(false);
        if (busy is not null) return new VehicleServiceResult(false, busy);
        try { return await service().ConfigureAwait(false); }
        finally { lock (_diagLock) _byHand[rms] = _tick; }
    }

    /// <summary>
    /// 重启对账。前提：网关已用同一持久日志构造（fence 先于入口恢复），内核恢复完成。
    ///      逐条活动认领按"作业存储 × 内核请求"两源对账，全部条件迁移、可重放：
    ///      Claimed+Accepted/Completed → 补标 Dispatched；Claimed+Queued → Queued；Claimed+NotFound（认领未提交）→ CloseClaim 后回池
    ///      （原 payload 依据已失效，不凭猜测重发）；Rejected/Cancelled/Ended → 按确定结果收尾；Closing → 继续关闭，不重发未登记段；
    ///      Dispatched/PickedUp+Completed → 不推进（路线完成≠作业完成，等业务取放证据）。
    ///      内核里有活跃请求却无对应活动认领（或车/段/版本不一致）→ 孤儿：冻结该车新派车并告警人工，不自动取消路线。
    /// </summary>
    private async Task<IReadOnlyList<string>> RecoverCoreAsync(int now)
    {
        var notes = new List<string>();
        var jobs = _store.All().Where(j => JobRules.IsActive(j.Status) && j.RequestId is not null).ToList();
        foreach (var j in jobs) await GuardAsync(j, "核对行走请求", () => RecoverJobAsync(j)).ConfigureAwait(false);   // 出错的留给每拍对账

        async Task RecoverJobAsync(JobRecord j)
        {
            var st = await _gateway.QueryRequestAsync(j.RequestId!).ConfigureAwait(false);
            switch (j.Status)
            {
                case JobStatus.Closing:
                    notes.Add($"恢复：{j.JobId} 关闭中，继续 CloseClaim（不重发未登记段）");
                    break;   // 交给 Reconcile 的 Closing 分支（同一路径，可重放）
                case JobStatus.Claimed:
                    if (st is RequestState.Accepted or RequestState.Completed or RequestState.Closing)   // 收尾中也说明内核已接收
                    { await _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.Claimed, JobStatus.Dispatched, now).ConfigureAwait(false); notes.Add($"恢复：{j.JobId} 补标 Dispatched"); }
                    else if (st == RequestState.Queued)
                    { await _store.TransitionAsync(j.JobId, j.ClaimVersion, JobStatus.Claimed, JobStatus.Queued, now, x => x.QueuedSinceTick = now).ConfigureAwait(false); notes.Add($"恢复：{j.JobId} 保留认领（Queued）"); }
                    else if (RequestProgressRules.IsConfirmedEnd(st) || st == RequestState.Ended)   // 含事件确认的 Failed
                    { await SettleDeadRequestAsync(j, now, $"恢复对账确定结果 {st}").ConfigureAwait(false); notes.Add($"恢复：{j.JobId} 按 {st} 收尾"); }
                    else
                    {
                        await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, now, "恢复：认领未提交（NotFound），关闭认领后回池").ConfigureAwait(false);
                        notes.Add($"恢复：{j.JobId} 认领未提交 → CloseClaim");
                    }
                    break;
                case JobStatus.Dispatched or JobStatus.PickedUp when st == RequestState.Completed:
                    notes.Add($"恢复：{j.JobId} 路线已完成，等业务取放证据推进阶段");
                    break;
            }
        }
        // ---- 孤儿：内核活跃请求无对应活动认领 ----
        var activeReq = _store.All().Where(j => JobRules.IsActive(j.Status) && j.RequestId is not null)
            .ToDictionary(j => j.RequestId!, j => j.ClaimedBy, StringComparer.Ordinal);
        foreach (var v in (await _builder.BuildAsync().ConfigureAwait(false)).Vehicles)
        {
            bool live = v.RouteId is not null || (v.Blocks & (VehicleBlock.Pending | VehicleBlock.Continuation)) != 0;
            if (v.RequestId is null || !live) continue;
            if (activeReq.TryGetValue(v.RequestId, out var owner) && owner == v.RmsId) continue;
            if (_store.All().Any(j => j.ClaimedBy == v.RmsId && JobRules.IsActive(j.Status) && v.RequestId.StartsWith(HoldRequestPrefix(j), StringComparison.Ordinal))) continue;   // 正去小黑屋
            bool added;
            lock (_diagLock) added = _orphans.Add(v.RmsId);
            if (added)
            {
                AddAlarm($"[{now}] 车{v.RmsId} 孤儿请求 {v.RequestId}（无对应活动认领），冻结新派车，转人工（不自动取消路线）");
                notes.Add($"恢复：车{v.RmsId} 孤儿请求");
            }
        }
        _recovered = true;
        IsDirty = true;
        return notes;
    }

    /// <summary>
    /// 车已证明空闲却还被作业侧锁着的，每拍放开：① 孤儿车身上已没有任何请求 → 解除孤儿冻结；
    /// ② 没下发过取货指令的待人工作业（段 1、充电 / 移位）→ 关闭认领回池（充电 / 移位作废）。取货以后的不自动解绑，等人工；
    /// 顺带给车上有货却没有作业、托板没放下、货来历不明的车报警（这些车不派新任务，见 StrategySnapshotBuilder）
    /// </summary>
    private async Task ReleaseIdleVehiclesAsync(SiteSnapshot ks, int now)
    {
        int[] orphans;
        lock (_diagLock) orphans = _orphans.ToArray();
        var active = _store.All().Where(j => j.ClaimedBy is not null && JobRules.IsActive(j.Status)).ToList();
        var manual = active.Where(j => j.Status == JobStatus.ManualRequired && j.Segment != 2).ToList();
        foreach (var v in ks.Vehicles.Where(v => v.IdleConfirmed && DispatchEligibility.IsIdle(v, ks.RunState)))
        {
            lock (_diagLock) if (_byHand.TryGetValue(v.RmsId, out int end) && now > end && now - end > 3) { _byHand.Remove(v.RmsId); _dirty = true; }   // 空闲证据 3 拍内有效，过了 3 拍还有就是做完后报的
            if (orphans.Contains(v.RmsId)) { ClearOrphan(v.RmsId); AddAlarm($"[{now}] 车{v.RmsId} 已空闲且没有未结束的请求，解除孤儿冻结"); }
            string? stray = active.Any(j => j.ClaimedBy == v.RmsId) ? null
                : v.Carrying == true ? "车上有货、没有对应作业"
                : v.Carrying is null ? "托板在上位，没有检测到货"
                : v.UnknownGoods ? "托板在低位、上方有货，但所在货位账上没有货" : null;
            if (stray is null) { if (_strayGoods.Remove(v.RmsId)) IsDirty = true; }   // 核对完了：车又能派
            else if (_strayGoods.Add(v.RmsId))
            {
                AddAlarm($"[{now}] 车{v.RmsId} 空闲，{stray}，不派新任务，请人工核对货物");
                await ManualCheckAsync(v.RmsId, $"车 {v.RmsId} 空闲，{stray}，不派新任务，请人工核对货物").ConfigureAwait(false);
            }
            foreach (var j in manual.Where(j => j.ClaimedBy == v.RmsId && (v.Carrying != true || j.Kind != IntentKind.Transport))) await GuardAsync(j, "与空闲车解绑", async () =>
            {
                if (!await PickupSentAsync(j).ConfigureAwait(false) && await CloseAndReleaseAsync(j.JobId, j.ClaimVersion, now, "待人工作业未取货、车已空闲").ConfigureAwait(false))
                {
                    IsDirty = true;
                    AddAlarm($"[{now}] {j.JobId} 待人工但未取货，车{v.RmsId} 已空闲：已与车解绑" + (j.Kind == IntentKind.Transport ? "并回池" : "并作废"));
                }
            }).ConfigureAwait(false);
        }
    }

    /// <summary>当前步骤没法自动往下走（指令没做完、结果对不上）：转人工并报警（alarm = false 只在任务上提示），保留车和作业的绑定</summary>
    public Task HoldForManualAsync(string jobId, int now, string why, bool alarm = true) => LockedAsync(async () =>
    {
        if (_store.Get(jobId) is { } j && JobRules.IsActive(j.Status)) await ToManualAsync(j, now, why, alarm).ConfigureAwait(false);
        return true;
    });

    /// <summary>人工：重做当前步骤（车况由业务桥接先核对）。返回不能做的原因，null = 已重新提交</summary>
    public Task<string?> RedoStepAsync(string jobId, int now) => LockedAsync(async () =>
        _stop.IsCancellationRequested || _store.Get(jobId) is not { Status: JobStatus.ManualRequired, ClaimedBy: not null } j
            ? "作业不在待人工状态，或没有绑定车" : await RestartSegmentAsync(j, now).ConfigureAwait(false));

    /// <summary>人工：确认解绑。车可以接别的任务，作业仍待人工，之后由人取消或完成。返回不能做的原因，null = 已解绑</summary>
    public Task<string?> UnbindAsync(string jobId, int now) => LockedAsync<string?>(async () =>
    {
        if (_stop.IsCancellationRequested || _store.Get(jobId) is not { Status: JobStatus.ManualRequired, ClaimedBy: int rms } j) return "作业不在待人工状态，或没有绑定车";
        if (await _gateway.CloseClaimAsync(_siteId, jobId, j.ClaimVersion).ConfigureAwait(false) != ClaimCloseState.Closed) return "车的上一条路线还没收尾，请等车停稳，或先登记车的位置";
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.ManualRequired, JobStatus.ManualRequired, now, x => { x.ClaimedBy = null; x.RequestId = null; }).ConfigureAwait(false)) return "作业状态刚变化，请重试";
        _refused.Remove(jobId);
        IsDirty = true;
        AddAlarm($"[{now}] {jobId} 人工确认与车{rms} 解绑");
        return null;
    });

    /// <summary>人工：把已解绑的待人工作业重新绑到车上（车况由业务桥接先核对），绑定后还要人点重发。返回不能做的原因，null = 已绑定</summary>
    public Task<string?> RebindAsync(string jobId, int rms, int now) => LockedAsync<string?>(async () =>
    {
        if (_stop.IsCancellationRequested || _store.Get(jobId) is not { Status: JobStatus.ManualRequired, ClaimedBy: null } j) return "作业不在待人工状态，或已经绑定了车";
        if (_store.All().FirstOrDefault(x => x.ClaimedBy == rms && JobRules.IsActive(x.Status)) is { } other) return $"车 {rms} 正在做 {other.JobId}";
        if (!await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.ManualRequired, JobStatus.ManualRequired, now, x => { x.ClaimVersion = j.ClaimVersion + 1; x.ClaimedBy = rms; }).ConfigureAwait(false)) return "作业状态刚变化，请重试";
        IsDirty = true;
        AddAlarm($"[{now}] {jobId} 人工重新绑定车{rms}");
        return null;
    });

    private readonly HashSet<int> _strayGoods = new();   // 车上有货却没有作业、已告警的车

    /// <summary>人工处置孤儿车后解除冻结。</summary>
    public void ClearOrphan(int rmsId) { lock (_diagLock) { if (_orphans.Remove(rmsId)) _dirty = true; } }

    /// <summary>业务确认取货完成 → 对同一认领车提交段2（Purpose=JobLoaded，RequestId 换段号，OrderTimeUtc 不变；不重新匹配）。待人工的作业由人确认取货完成后也走这里</summary>
    private async Task<SubmitOutcome> ConfirmPickupCoreAsync(string jobId, int now)
    {
        var j = _store.Get(jobId) ?? throw new ArgumentException(jobId);
        string rid = JobRules.RequestIdOf(_siteId, jobId, 2, j.ClaimVersion);
        if (j.Segment != 1 || j.Status is not (JobStatus.Dispatched or JobStatus.ManualRequired)
            || !await _store.TransitionAsync(jobId, j.ClaimVersion, j.Status, JobStatus.PickedUp, now, x => { x.Segment = 2; x.RequestId = rid; }).ConfigureAwait(false))
            return new SubmitOutcome(SubmitStatus.Rejected, $"状态不符：{j.Status}");
        PortUsed(j.Pickup);
        return await SubmitLoadedAsync(_store.Get(jobId)!, now).ConfigureAwait(false);
    }

    /// <summary>提交送货段（作业已是 PickedUp、段 2，请求号已定）</summary>
    private async Task<SubmitOutcome> SubmitLoadedAsync(JobRecord j, int now)
    {
        string jobId = j.JobId, rid = j.RequestId!;
        var ks = await _builder.CaptureAsync().ConfigureAwait(false);
        if ((DropWait(j, ks.LoadedCells ?? new HashSet<int>()) ?? PortWait(j, ks) ?? RefusedWait(j, ks)) is { } wait)
        {
            _holding[jobId] = 0;   // 请求先不提交，下一拍起由 RefreshWaitsAsync 送去小黑屋、等能放了再送
            return new SubmitOutcome(SubmitStatus.Queued, Describe(wait));
        }
        await ClearLaneAsync(jobId, j.Dropoff.CellIdx, new HashSet<int> { j.ClaimedBy!.Value }, now).ConfigureAwait(false);
        var snap = await BuildAsync().ConfigureAwait(false);
        var v = snap.Vehicles.First(x => x.RmsId == j.ClaimedBy);
        // 段2 是新 RequestId，携带本车最新代次
        var req = new MoveRequest(_siteId, rid, v.RmsId, jobId, 2, j.Dropoff, j.Priority, j.OrderTimeUtc, DispatchPurpose.JobLoaded, false,
            j.ClaimVersion, snap.BuildId, snap.ConfigVersion, v.Generation, new RemainingIntentSpec(null, MoveKind.DropOff, "卸货"));
        _requests[rid] = req;
        var o = await _gateway.SubmitAsync(req).ConfigureAwait(false);
        if (o.Status == SubmitStatus.Rejected)
        {
            // 段1已取货的作业不因段2拒绝自动回 New，也不转人工。没有路、会互相堵死的，去空货位等原因没了再送；其余的（车故障、正在取消上一条路线、写库出错）
            // 下一拍对账按“请求已终止”处理：车一空闲、车况核对得上就再提交，对不上才转人工
            TaskWait? w = o.NoPath ? new TaskWait(TaskWait.NoRoute, j.Dropoff.CellIdx) : o.BlockedBy is int by ? new TaskWait(TaskWait.PortCar, j.Dropoff.CellIdx, RmsId: by) : null;
            if (_refused.GetValueOrDefault(jobId).Reason != o.Reason) AddAlarm($"[{now}] {jobId} 段2被拒（{o.Reason}），{(w is null ? "车能动了就再提交" : Describe(w))}");   // 同一个原因只记一次
            _refused[jobId] = (o.Reason, j.Dropoff.CellIdx, w, 0);
            if (w is not null) _holding[jobId] = 0;
        }
        else _refused.Remove(jobId);
        if (o.Status == SubmitStatus.Unknown)
            await _store.TransitionAsync(jobId, j.ClaimVersion, JobStatus.PickedUp, JobStatus.PickedUp, now, x => x.UnknownSinceTick = now).ConfigureAwait(false);
        return o;
    }

    /// <summary>业务确认卸货完成 → 作业完成 + 关闭认领（fence 防迟到段）。</summary>
    private async Task ConfirmDropoffCoreAsync(string jobId, int now)
    {
        var j = _store.Get(jobId) ?? throw new ArgumentException(jobId);
        _refused.Remove(jobId);
        PortUsed(j.Dropoff);   // 先作废这个站台以前的检测结果，再结束作业，排在后面的车不会凭旧结果进去
        if (await _store.CompleteAsync(jobId, j.ClaimVersion, now).ConfigureAwait(false)) await _gateway.CloseClaimAsync(_siteId, jobId, j.ClaimVersion).ConfigureAwait(false);
        IsDirty = true;
    }

    // 移位途中被新单叫走的旧认领：等内核不再走它的路线了再关闭（先关会把车叫停，新单反而提交不上）
    private readonly List<(int RmsId, string JobId, long ClaimVersion, string RequestId)> _closeLater = new();

    private async Task CloseReplacedClaimsAsync()
    {
        if (_closeLater.Count == 0) return;
        var states = await _gateway.QueryRequestsAsync(_closeLater.Select(x => x.RequestId)).ConfigureAwait(false);
        foreach (var x in _closeLater.Where(x => states[x.RequestId] is not (RequestState.Accepted or RequestState.Queued or RequestState.Closing)).ToList())
            await GuardCarAsync(x.RmsId, "关闭旧认领", async () => { if (await _gateway.CloseClaimAsync(_siteId, x.JobId, x.ClaimVersion).ConfigureAwait(false) == ClaimCloseState.Closed) _closeLater.Remove(x); }).ConfigureAwait(false);
    }
}
