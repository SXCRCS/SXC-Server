// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Occupancy.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节8.4-Shk-执行期占用】执行期占用的收回出口与审计（设计方案 v0.7E §8.4、§10、§9.4）：
// yzc: ① 多许可车被覆盖式重发后，旧路线已许可未走完的部分是残余占用；车走不到多许可点时，唯一合法出口是旧路线的停稳步——
// yzc:    停稳步承诺"车停在该步、整车就位、该车全部后续命令（含已收下的新路线）作废、车不会再动"，内核据此把实际停下的位置合法化为停步，
// yzc:    占用收缩到停稳位置，直接结束当前路线（不经收尾），从停稳位姿重新排队接续原作业；
// yzc: ② 没有停稳证据：占用不缩、不签新许可（收尾中），超时只告警 / 转故障转人工，从不靠时间释放；
// yzc: ③ 每一次换路线、每一条停稳证据的处理结果、每一次收尾滞留都发结构化审计事件。
public sealed partial class SiteRuntime {

    // yzc: 【章节8.4-Shk-执行期占用】审计事件环形缓冲（最近 1000 条）与单调序号
    private readonly List<KernelAuditEvent> _audit = new();
    private long _auditSeq;

    // yzc: 【章节8.4-Shk-执行期占用】每车最多记住几条已被替换的旧路线（够覆盖"残余 + 第 0 步再覆盖"的嵌套）
    private const int SupersededKeep = 4;

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】追加一条审计事件（门锁内调用）</summary>
    private void Audit(Func<long, int, DateTime, KernelAuditEvent> make) {
        var e = make(++_auditSeq, Now, _clock.UtcNow);
        _audit.Add(e);
        if (_audit.Count > 1000) _audit.RemoveRange(0, _audit.Count - 1000);
        EmitAudit(e);   // shk：同时交给审计外发通道（接了 IKernelAuditSink 才有效），按产生顺序落库，环形缓冲覆盖也不丢【迁移方案§5-C-14】
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】S4：同步落库统一处置——成功返回 true；抛异常不向上抛，进 PersistFault 冻结（停新增许可与新提交），
    /// yzc: 由 ServiceFreezes 按拍整组重写对账；记审计 PersistWriteFailed。staleRouteId = 库里残留、对账时要删除的路线号
    /// </summary>
    private bool TryPersistSync(VehicleRuntime v, Action write, string what, string? staleRouteId = null) {
        try { write(); return true; }
        catch (Exception ex) {
            EnterPersistFault(v, staleRouteId, ex, what);
            Audit((seq, tick, utc) => new PersistWriteFailed(seq, tick, utc, v.RmsId, what, true, ex.Message, "PersistFault 冻结，按拍整组重写对账"));
            return false;
        }
    }

    // yzc: 【章节8.4-Shk-执行期占用】S5：异步写（只缩小占用的写）失败的观测队列。回调线程只入队，不碰内核状态，单写者不变；Pump 里由写者线程取出处理
    private readonly System.Collections.Concurrent.ConcurrentQueue<(int RmsId, string What, string Error)> _asyncWriteFaults = new();

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】S5：给异步写挂故障观察；回调线程只入队，不碰内核状态</summary>
    private void ObserveAsyncWrite(Task t, int rmsId, string what) {
        if (t.IsCompletedSuccessfully) return;
        t.ContinueWith(x => _asyncWriteFaults.Enqueue((rmsId, what, x.Exception?.GetBaseException().Message ?? "未知错误")),
                       TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】S5：写者线程里取空异步写失败队列（按车去重）：告警 + 审计 + 同步补写当前位置组与附加冻结格；补写再失败进 PersistFault
    /// </summary>
    private void ServiceAsyncWriteFaults() {
        if (_asyncWriteFaults.IsEmpty) return;
        var seen = new HashSet<int>();
        while (_asyncWriteFaults.TryDequeue(out var f)) {
            if (!seen.Add(f.RmsId)) continue;
            if (!_vehicles.TryGetValue(f.RmsId, out var v)) {
                // shk：不属于某辆车的异步写（如租约释放墓碑，rmsId = -1）失败：只告警，不补写位置组——释放墓碑丢了重启重扫会补齐【迁移方案§5-C-2】
                Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, null, $"异步落库失败（{f.What}：{f.Error}），库里占用偏大（安全），重启重扫补齐");
                continue;
            }
            Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
                  $"车{v.RmsId} 异步落库失败（{f.What}：{f.Error}），库里占用偏大（安全），现同步补写当前位置组");
            Audit((seq, tick, utc) => new PersistWriteFailed(seq, tick, utc, v.RmsId, f.What, false, f.Error, "同步补写"));
            TryPersistSync(v, () => { SaveProgress(v, sync: true); SaveExtraCells(v, sync: true); }, "异步写补写");
        }
    }

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】执行期占用的有序快照（审计用）</summary>
    private static IReadOnlyList<int> OccSnapshot(VehicleRuntime v) => v.OccupiedCells().OrderBy(c => c).ToList();

    /// <summary>yzc: 【章节8.4-Shk-执行期占用】记一条停稳证据处理结果</summary>
    private void AuditStop(VehicleRuntime v, VehicleTaskProgress e, int? stopCell, StopEvidenceOutcome outcome, string? endedRouteId,
                           IReadOnlyList<int> before, bool requeued, string detail) =>
        Audit((seq, tick, utc) => new StopEvidenceHandled(seq, tick, utc, v.RmsId, e.RouteId, e.Status, e.StopStep, stopCell, outcome,
                                                          endedRouteId, before, OccSnapshot(v), requeued, detail));

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】换路线写组成功后：记下被替换的旧路线（供迟到的旧路线停稳步识别），发 RouteReplaced（策略规格 A1）。
    /// yzc: oldC / oldG = 替换瞬间旧路线水位；残余是否保留看当前残余是否就是这条旧路线
    /// </summary>
    private void OnRouteReplacedCommitted(VehicleRuntime v, Route oldRoute, int oldC, int oldG, Route newRoute, string label) {
        v.SupersededRoutes.RemoveAll(x => x.RouteId == oldRoute.RouteId);
        v.SupersededRoutes.Add((oldRoute.RouteId, oldG));
        if (v.SupersededRoutes.Count > SupersededKeep) v.SupersededRoutes.RemoveAt(0);
        bool residualKept = v.Residual?.Route.RouteId == oldRoute.RouteId;
        int oldGoal = oldRoute.Poses[oldRoute.LastStep].CellIdx, newGoal = newRoute.Poses[newRoute.LastStep].CellIdx;
        int oldEta = VehicleRuntime.PlannedArrival(oldRoute, oldRoute.LastStep), newEta = VehicleRuntime.PlannedArrival(newRoute, newRoute.LastStep);
        bool etaInvalidated = oldGoal != newGoal || oldEta != newEta;
        string? rid = newRoute.Job?.RequestId ?? oldRoute.Job?.RequestId;
        Audit((seq, tick, utc) => new RouteReplaced(seq, tick, utc, v.RmsId, rid, oldRoute.RouteId, newRoute.RouteId, newRoute.CommitVersion,
                                                    etaInvalidated, newRoute.Purpose, oldC, oldG, residualKept, label));
        Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 换路线 {oldRoute.RouteId} → {newRoute.RouteId}（请求 {rid ?? "-"}，提交版本 {newRoute.CommitVersion}，旧水位 {oldC}~{oldG}" +
              $"{(residualKept ? $"，旧路线第 {oldC}~{oldG} 步转残余占用" : "")}）");
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】采信一条停稳证据并收缩占用（§8.4 收回规则②、§10 L1949"采信残余旧路线的停稳步 → 失败，直接结束，不经收尾"）：
    /// yzc: 车停在 stopPose——清残余、以停稳位姿结束当前路线（清车尾、删软预约、释放方向锁），向适配层补发取消（停稳步承诺已作废它，取消只防万一），
    /// yzc: 再从停稳位姿重新排队到原终点（临时退让有续程槽的由续程接续；人工取消中的不续）。调用方已核实证据有效
    /// </summary>
    private void LegalizeStop(VehicleRuntime v, VehicleTaskProgress e, Pose stopPose, string why) {
        var before = OccSnapshot(v);
        var cur = v.Route!;
        bool cancelJob = v.CancelRequested;   // yzc: 人工取消中 → 作业已取消，不再续原终点
        int goal = cur.Poses[cur.LastStep].CellIdx;
        var curJob = cur.Job;
        bool wasClosing = v.IsClosing || v.CancelRequested;
        if (v.Residual != null) { _table.RemoveRoute(v.Residual.Route.RouteId); v.Residual = null; }
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：经进终态的唯一入口——当前路线直接结束（不经收尾），终态 = 取消中则已取消、否则失败（原来写死失败，人工取消的作业显示为失败）；
        // yzc: 重新排队在结束写组之后、审计之前做，审计带 Requeued（作业存储据此判"指令失败、作业仍在执行"）
        bool requeue = false;
        FinishRoute(v, stopPose, RouteStateRules.TerminalOnSupersededStop(v.RouteState?.CancelMode), RouteStateCause.SupersededStop,
                    $"{e.RouteId} 第 {e.StopStep} 步停稳证据合法化：{why}", stopStep: e.StopStep, afterEnd: () => {
            requeue = !cancelJob && curJob != null && v.Continuation == null && v.State == VehicleState.Idle && v.LastConfirmed.CellIdx != goal;
            if (requeue)
                SetPending(v, NewPending(goal, curJob!, RouteFailReason.None, cur.Purpose));   // yzc: 沿用原作业的完整定序键与路线用途重试（编排层 #7、避让规格 §16.4）
            return requeue;
        });
        // yzc: 先改完内存再通知适配层取消（同线程重入回来的旧事件按路线号已对不上，会被丢弃）
        if (!wasClosing) {
            try { WaitDevice(ct => _cmd.CancelRouteAsync(v.RmsId, CancelMode.Immediate, ct), "取消路线"); }   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
            catch (Exception ex) { Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} 取消路线 {cur.RouteId} 失败：{ex.Message}"); }
        }
        AuditStop(v, e, stopPose.CellIdx, StopEvidenceOutcome.Legalized, cur.RouteId, before, requeue, why);
        Raise(AlarmLevel.Info, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 停稳证据合法化：{e.RouteId} 第 {e.StopStep} 步（Cell{stopPose.CellIdx}）定为停步，占用 {before.Count} → {v.OccupiedCells().Count} 格，" +
              $"当前路线 {cur.RouteId} 直接结束{(requeue ? $"，从停稳位置重新排队到 Cell{goal}" : "")}（{why}）");
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】已被替换、且残余已走完（或替换时 G=C 根本没有残余）的旧路线送来停稳步。原实现按"路线号对不上"静默丢弃——
    /// yzc: 但停稳步承诺覆盖该车全部后续命令，新路线在适配层已经作废，内核却还等它执行：没有任何出口，只能人工。按 §8.4 处理：
    /// yzc: ① 车已在新路线上确认前进（C ≥ 1）→ 迟到证据，丢弃并记审计；② 有附加冻结格 / 另一条残余未走完 → 不采信，转收尾中；
    /// yzc: ③ 停稳步 ≠ 替换瞬间的已许可步（新路线第 0 步）→ 与内核已确认的位置矛盾，不钳位，转故障；④ 否则车就停在新路线第 0 步：合法化为停步
    /// </summary>
    private void OnSupersededStopped(VehicleRuntime v, VehicleTaskProgress e, int grantedAtReplace) {
        var before = OccSnapshot(v);
        int st = e.StopStep!.Value;
        if (v.Route is not { } cur) {
            AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, before, false, "车已无活跃路线，旧路线停稳步不再改变占用");
            Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"车{v.RmsId} 已替换路线 {e.RouteId} 的停稳步 {st} 迟到（车已无活跃路线），丢弃");
            return;
        }
        if (v.ConfirmedStep >= 1) {
            AuditStop(v, e, null, StopEvidenceOutcome.Stale, null, before, false, $"车已在新路线 {cur.RouteId} 上确认到第 {v.ConfirmedStep} 步");
            Raise(AlarmLevel.Info, AlarmKind.StaleEvent, v.RmsId, $"车{v.RmsId} 已替换路线 {e.RouteId} 的停稳步 {st} 迟到（新路线已确认前进），丢弃");
            return;
        }
        Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId,
              $"车{v.RmsId} 已替换路线 {e.RouteId} {e.Status}（停稳步 {st}）：停稳步承诺作废了已收下的新路线 {cur.RouteId}");
        if (v.ExtraCells.Count > 0 || v.Residual != null) {
            string why = v.ExtraCells.Count > 0 ? "有附加冻结格，停稳步不采信" : "另一条旧路线残余还没走完，停稳步不采信";
            EnterClosing(v, RouteStateRules.CauseOf(e.Status), e.Status, $"已替换路线 {e.RouteId} {e.Status}：{why}");
            AuditStop(v, e, null, StopEvidenceOutcome.NotTrusted, null, before, false, why);
            return;
        }
        if (st != grantedAtReplace) {
            StopStepOutOfRange(v, cur, st, $"已替换路线 {e.RouteId} {e.Status}（替换时已许可到第 {grantedAtReplace} 步，残余已确认走完）");
            AuditStop(v, e, null, StopEvidenceOutcome.OutOfRange, null, before, false, $"停稳步 {st} ≠ 替换时已许可步 {grantedAtReplace}");
            return;
        }
        LegalizeStop(v, e, cur.Poses[0], "旧路线停稳在新路线第 0 步，新路线已在适配层作废");
    }

    /// <summary>
    /// yzc: 【章节8.4-Shk-执行期占用】§9.4 收尾滞留：收尾中（路线已失败 / 拒绝 / 取消，无有效停稳证据）、手里已没有未走完的许可且一直不动——
    /// yzc: 超过 ClosingStallTicks → Warning 告警 + 向适配层发一次取消要停稳证据（做得到的设备据此回报停稳步，内核照常按收回规则②采信）；
    /// yzc: 再超 ClosingFaultTicks（附录 A #30）→ 转故障、占用冻结（原范围一格不缩）、Critical 告警转人工（人工登记位置是唯一出口）。
    /// yzc: 仍有未走完的许可 / 残余的，由停滞检测（DetectStalls）负责。
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11：扩为"等停稳证据滞留"——收尾中与**已请求取消**同一套计时与处置（原来取消发出后设备不回停稳步，
    /// yzc: 车停在许可末端永远占着、无告警）；取消中要证据时按原取消方式再发一次。待确认人工登记的车由登记超时（#39）处理，这里跳过
    /// </summary>
    private void ScanClosing(int now) {
        foreach (var v in _vehicles.Values.Where(x => x.AwaitsStopEvidence && !x.IsFrozen && x.PendingRegistration == null).ToList()) {
            if (v.HasUnwalkedGrant || v.HasUnwalkedResidual) continue;   // yzc: 【章节8.4-Shk-执行期占用】S1：跳过条件改用 c* 口径（原用 c，许可末端是原地步时收尾滞留永远不计）
            int since = Math.Max(v.ClosingSinceTick, v.ConfirmedAtTick);
            var r = v.Route!;
            string what = v.IsClosing ? "收尾" : "取消";
            if (!v.ClosingEvidenceRequested && now - since > _cfg.ClosingStallTicks) {
                v.ClosingEvidenceRequested = true;
                Raise(AlarmLevel.Warning, AlarmKind.VehicleStalled, v.RmsId,
                      $"车{v.RmsId} {what}滞留：路线 {r.RouteId} {what}中已 {now - since} 拍没有停稳证据（阈值 {_cfg.ClosingStallTicks}），占用保持，要求适配层补报停稳步");
                Audit((seq, tick, utc) => new ClosingStalled(seq, tick, utc, v.RmsId, r.RouteId, since, OccSnapshot(v), false, $"{what}中：要求适配层补报停稳步"));
                try { WaitDevice(ct => _cmd.CancelRouteAsync(v.RmsId, v.RouteState?.CancelMode ?? CancelMode.FinishCurrentSegment, ct), "取消路线"); }   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
                catch (Exception ex) { Raise(AlarmLevel.Warning, AlarmKind.ReplanFailed, v.RmsId, $"车{v.RmsId} {what}要证据的取消调用失败：{ex.Message}"); }
                continue;   // yzc: 取消调用里同线程重入的停稳证据可能已经结束了路线，下一拍再看
            }
            if (now - since <= _cfg.ClosingStallTicks + _cfg.ClosingFaultTicks) continue;
            EnterFault(v, VehicleStateCause.ClosingTimeout, $"{what}滞留超时");   // yzc: 【章节8.3-Shk-车辆状态机】唯一迁移入口
            var occ = OccSnapshot(v);
            Raise(AlarmLevel.Critical, AlarmKind.VehicleStalled, v.RmsId,
                  $"车{v.RmsId} {what}滞留超时：路线 {r.RouteId} {what} {now - since} 拍仍无停稳证据（阈值 {_cfg.ClosingStallTicks}+{_cfg.ClosingFaultTicks}），" +
                  $"转故障，占用冻结在 {occ.Count} 格不释放，需人工到现场确认后登记位置");
            Audit((seq, tick, utc) => new ClosingStalled(seq, tick, utc, v.RmsId, r.RouteId, since, occ, true, $"{what}中：转故障，待人工登记位置"));
        }
    }
}
