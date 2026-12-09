// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.VehicleState.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

using static Kean.Domain.Kernel.Enums.VehicleLife;

// yzc: 【章节8.3-Shk-车辆状态机】车辆状态机（方案 v0.7E §8.3，E-4 / E-5 / E-10）：两维模型 生命周期 × 在线性，空闲 / 作业中由路线派生。
// yzc: 本文件是车辆状态的唯一写入口（规则本身在纯函数类 VehicleStateRules，这里只做"调规则 + 统一副作用"）：
// yzc:   InitLife  —— 初始化（注册 / 重建），不走迁移表，写库失败抛给宿主；
// yzc:   Transit   —— 生命周期迁移，按 §8.3.2 迁移总表校验 (来源, 目标, 原因)；E-10 R1：表外迁移 = 拒绝 + 严重告警 + 审计（不抛异常打断单写者循环，附录 A #40 可切回抛异常）；
// yzc:   SetOnline —— 在线性变化（可调度的车掉线同时转定位中，同样过迁移表）；
// yzc:   ManualRegisterPosition / ManualExit / ManualEnterMaintenance —— 人工迁移的前置条件（§8.3.5、§8.13），返回 ManualResult；
// yzc:   ScanOfflineTimeout / ScanPendingRegistrations / OnCommandsInvalidated —— E-10 离线超时转维护、两段式人工登记。
// yzc: 统一副作用一处完成（ApplyStateChange）：先写车辆状态写组；E-10 R2：写失败时内存照常迁移、车进 PersistFault 按拍对账（与 E-7 TryPersistSync 同一口径）；
// yzc: 冻结时出待重评估清单、清挂起记录、删除该车全部软预约；解冻时排重规划；规划代次 / 场地变化版本 +1；记进入时刻与原因；发 VehicleStateChanged 审计。
public sealed partial class SiteRuntime {

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】迁移总表查询（转发到纯规则，验收兼容）</summary>
    internal static bool IsLegalTransition(VehicleLife from, VehicleLife to, VehicleStateCause cause) => VehicleStateRules.IsLegal(from, to, cause);

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】初始化（注册：定位中、不在线；重建：故障 / 维护连同原因、进入时刻与说明原样还原，其余定位中、在线）。不走迁移表。
    /// yzc: keepCause / sinceUtc / keepDetail 只给重建用（审计仍记 cause）
    /// </summary>
    private void InitLife(VehicleRuntime v, VehicleLife life, bool online, VehicleStateCause cause, string detail,
                          VehicleStateCause? keepCause = null, DateTime? sinceUtc = null, string? keepDetail = null) =>
        ApplyStateChange(v, life, online, cause, detail, init: true, keepCause: keepCause, sinceUtc: sinceUtc, keepDetail: keepDetail);

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】生命周期迁移（唯一入口）：按 §8.3.2 迁移总表校验 (来源, 目标, 原因)；进可调度要求在线（不变量）。
    /// yzc: E-10 R1：不合法 → 拒绝（状态与占用都不变）+ Critical 告警 + VehicleStateRejected 审计，返回 false；调用方按返回值处理。
    /// yzc: 自环不改进入时刻、原因与说明，只落库与审计
    /// </summary>
    private bool Transit(VehicleRuntime v, VehicleLife to, VehicleStateCause cause, string detail, string? op = null) {
        if (!CheckEdge(v, to, cause, op)) return false;
        if (to == Schedulable && !v.Online) {
            RejectState(v, to, cause, StateRejectKind.IllegalTransition, "不在线却要转可调度（违反不变量“不在线 ⇒ 非可调度”）", op);
            return false;
        }
        ApplyStateChange(v, to, v.Online, cause, detail, op: op);
        return true;
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】E-10 R1：迁移表校验；不合法即拒绝并留痕</summary>
    private bool CheckEdge(VehicleRuntime v, VehicleLife to, VehicleStateCause cause, string? op) {
        if (VehicleStateRules.IsLegal(v.Life, to, cause)) return true;
        RejectState(v, to, cause, StateRejectKind.IllegalTransition, $"{v.Life} → {to}（原因 {cause}）不在 §8.3.2 迁移总表内", op);
        return false;
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】E-10 R1 / R8：状态请求被拒的统一处置——告警 + 审计，状态与占用不变。
    /// yzc: 表外迁移是实现缺陷：上线形态只拒绝（Critical），开发期（附录 A #40 StrictStateTransitions）抛异常暴露
    /// </summary>
    private void RejectState(VehicleRuntime v, VehicleLife to, VehicleStateCause cause, StateRejectKind kind, string reason, string? op) {
        if (kind == StateRejectKind.IllegalTransition && _cfg.StrictStateTransitions)
            throw new InvalidOperationException($"非法车辆状态迁移：车{v.RmsId} {reason}");
        if (kind == StateRejectKind.IllegalTransition)
            Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, v.RmsId, $"非法车辆状态迁移已拒绝：车{v.RmsId} {reason}；状态与占用不变（实现缺陷，请排查触发点）");
        else
            Raise(AlarmLevel.Warning, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} {reason}");
        Audit((seq, tick, utc) => new VehicleStateRejected(seq, tick, utc, v.RmsId, v.Life, to, cause, kind, reason, op));
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】E-10 R8：人工操作被拒——留痕并返回给处置界面</summary>
    private ManualResult RejectManual(VehicleRuntime v, VehicleLife to, VehicleStateCause cause, StateRejectKind kind, string reason, string? op) {
        RejectState(v, to, cause, kind, reason, op);
        return ManualResult.No(reason);
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】§8.3.3 在线性变化。可调度的车掉线同时转定位中（迁移表 可调度 → 定位中 / 掉线，同样过表）；
    /// yzc: 定位中 / 故障 / 维护的车只改标志，生命周期不变。sinceUtc = 在线性变化时刻（只给重建后恢复超时沿用库里的离线起点）。无变化或被拒返回 false
    /// </summary>
    private bool SetOnline(VehicleRuntime v, bool online, VehicleStateCause cause, string detail, DateTime? sinceUtc = null) {
        if (v.Online == online) return false;
        var toLife = !online && v.Life == Schedulable ? Locating : v.Life;
        if (toLife != v.Life && !CheckEdge(v, toLife, cause, null)) return false;
        ApplyStateChange(v, toLife, online, cause, detail, onlineSinceUtc: sinceUtc);
        return true;
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】§8.3.2 统一副作用（所有状态变化的唯一落点）：
    /// yzc: ① 组装车辆状态写组（迁移后的完整新值）并写库。初始化：写失败抛给宿主。其余：E-10 R2 写失败不抛出——内存照常迁移（迁移由证据 / 人工决定，
    /// yzc:    冻结方向更保守，解冻方向由 PersistFault 冻结新增许可兜住），车进 PersistFault 按拍整组重写对账；被删软预约路线号暂存到对账写成为止；
    /// yzc: ② 改内存（生命周期 / 在线性 / 原因 / 进入时刻 / 说明；自环与纯在线性变化不改原因、进入时刻与说明）；
    /// yzc: ③ 冻结（可调度且在线 → 其它）：出待重评估清单、清挂起记录（冻结车不是等待者，§9.1）、删除该车全部软预约——不变量"冻结 ⇒ 无窗口"；
    /// yzc: ④ 规划代次 +1、场地变化版本 +1、VehicleStateChanged 审计；
    /// yzc: ⑤ 解冻（其它 → 可调度且在线）：非收尾中、还有未许可步 → 排重规划（与重启恢复同一路径）
    /// </summary>
    private void ApplyStateChange(VehicleRuntime v, VehicleLife toLife, bool toOnline, VehicleStateCause cause, string detail,
                                  bool init = false, VehicleStateCause? keepCause = null, DateTime? sinceUtc = null, string? keepDetail = null,
                                  DateTime? onlineSinceUtc = null, string? op = null) {
        var fromLife = v.Life;
        var fromState = init ? VehicleState.Unregistered : v.State;
        bool wasLive = !init && v.Life == Schedulable && v.Online;
        bool isLive = toLife == Schedulable && toOnline;
        bool lifeChanged = init || fromLife != toLife;
        bool onlineChanged = init || v.Online != toOnline;
        var utcNow = _clock.UtcNow;
        var stateCause = lifeChanged ? keepCause ?? cause : v.StateCause;
        var since = lifeChanged ? sinceUtc ?? utcNow : v.StateSinceUtc;
        var stateDetail = lifeChanged ? keepDetail ?? WithOperator(detail, op) : v.StateDetail;
        var onlineSince = onlineChanged ? onlineSinceUtc ?? utcNow : v.OnlineSinceUtc;
        var dropped = wasLive && !isLive ? ReservedRouteIds(v) : (IReadOnlyList<string>)Array.Empty<string>();
        // yzc: E-10 R2：上次写失败未落库的被删路线号并入本次写组（软预约若将来落库，同事务删除的义务不丢）
        var toDrop = v.UnpersistedDroppedRouteIds.Count == 0 ? dropped : v.UnpersistedDroppedRouteIds.Concat(dropped).Distinct().ToList();

        // yzc: ① 写库：写组是迁移后的完整新值（对外状态按新两维 + 当前路线投影）
        var record = new VehicleStateRecord(VehicleStateRules.Project(toLife, toOnline, v.Route != null), toLife, toOnline, stateCause, since,
                                            stateDetail, toDrop, onlineSince, op,
                                            NewOp("VehicleState", v.RmsId, null));   // shk：车辆状态写组带操作身份【v0.4 §3.7】
        // shk：D-1：冻结前对外状态——由"可调度且在线"转冻结时记下迁移前的对外投影，只供展示（注册初始化为 Unregistered）【迁移方案§2.3.8】
        var beforeFreeze = !init && wasLive && !isLive ? fromState : v.StateBeforeFreeze;   // shk：初始化沿用（注册 = Unregistered，重建 = 库里还原值）
        // shk：线 B：状态写组改为整行快照写（Kind=State），快照里的状态列 = 本次新写组；写成后才记为"最近写成的状态写组"【迁移方案§2.3.8】
        Task WriteState() => SaveVehicleTask(v, VehicleWriteKind.State,
                                             s => s with { StateRecord = record, State = record.State, StateBeforeFreeze = beforeFreeze }, op: record.Op);
        if (init) {
            WaitStore(WriteState(), "SaveVehicleStateAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
            v.UnpersistedDroppedRouteIds = Array.Empty<string>();
            v.PersistedStateRecord = record; OnOpPersisted(v, record.Op);
        } else {
            bool ok = TryPersistSync(v, () => WaitStore(WriteState(), "SaveVehicleStateAsync"), "车辆状态写组");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
            v.UnpersistedDroppedRouteIds = ok ? Array.Empty<string>() : toDrop;
            if (ok) { v.PersistedStateRecord = record; OnOpPersisted(v, record.Op); }
        }
        v.StateBeforeFreeze = beforeFreeze;

        // yzc: ② 改内存
        v.ApplyOnline(toOnline, onlineSince);
        if (lifeChanged) {
            int tick = sinceUtc is DateTime s ? Now - (int)Math.Max(0, (utcNow - s).TotalMilliseconds / _map.TickMs) : Now;
            v.ApplyLife(toLife, stateCause, tick, since, stateDetail);
        }
        // yzc: ③ 冻结
        if (wasLive && !isLive) {
            ClearPendingReeval(v);
            SetHold(v, null);   // yzc: E-10 R6：冻结车不是等待者（§9.1），旧挂起记录与计时作废；解冻后由重算重新登记、从头计时
            foreach (var routeId in dropped) _table.RemoveRoute(routeId);
        }
        // yzc: ④
        v.Generation++;     // yzc: 编排层 #4：状态变了，基于旧状态的规划结果不得提交
        _changeVersion++;   // yzc: 状态变了，排队的请求可能可以重试了
        var toState = v.State;
        Audit((seq, tick, utc) => new VehicleStateChanged(seq, tick, utc, v.RmsId, fromState, toState, fromLife, toLife, toOnline, cause, detail, op));
        // yzc: ⑤ 解冻
        if (!wasLive && isLive && !init) {
            // yzc: 【章节8.4-Shk-执行期占用】S7：解冻重置收尾计时（收尾滞留只计可调度且在线的时间，冻结期间不计，避免解冻同拍就超时转故障）
            if (v.AwaitsStopEvidence) { v.ClosingSinceTick = Now; v.ClosingEvidenceRequested = false; }   // yzc: 【章节10-Shk-指令与任务状态机】E-11：取消中同口径
            QueueReplanIfNoReservations(v);
        }
    }

    private static string WithOperator(string detail, string? op) => op == null ? detail : $"{detail}（操作人 {op}）";

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】该车在预约表里有窗口的路线号（当前路线与残余旧路线）——冻结时要删的就是它们</summary>
    private IReadOnlyList<string> ReservedRouteIds(VehicleRuntime v) {
        var ids = new List<string>(2);
        if (v.Residual is { } res && _table.HasRoute(res.Route.RouteId)) ids.Add(res.Route.RouteId);
        if (v.Route is { } r && _table.HasRoute(r.RouteId)) ids.Add(r.RouteId);
        return ids;
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】E-10 验收入口：经单写者门锁直接请求一次生命周期迁移（只给验收构造"表外迁移"用，生产代码不调）。
    /// yzc: 返回是否迁移成功；严格模式（附录 A #40）下表外迁移抛异常
    /// </summary>
    internal bool TransitForAcceptance(int rmsId, VehicleLife to, VehicleStateCause cause) =>
        Run(() => _vehicles.TryGetValue(rmsId, out var v) && Transit(v, to, cause, "验收注入"));

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】只读查询：某路线在预约表里是否还有窗口（验收核对"冻结 ⇒ 无窗口"用，经单写者门锁读）</summary>
    internal bool HasReservations(string routeId) => Run(() => _table.HasRoute(routeId));

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】当前状态的写组（不迁移、不删窗口：落库对账重写用）。E-10 R2：带上写失败暂存的被删路线号，
    /// yzc: 对账写成后由 OnStateRecordReconciled 清掉
    /// </summary>
    private VehicleStateRecord CurrentStateRecord(VehicleRuntime v) =>
        new(v.State, v.Life, v.Online, v.StateCause, v.StateSinceUtc, v.StateDetail, v.UnpersistedDroppedRouteIds, v.OnlineSinceUtc);

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】E-10 R2：对账写组写成——暂存的被删路线号已随写组落库</summary>
    private static void OnStateRecordReconciled(VehicleRuntime v) => v.UnpersistedDroppedRouteIds = Array.Empty<string>();

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】进故障的统一入口：维护是人工处置态，设备 / 停稳证据等自动原因不把它降级为故障，只告警（§8.3.2 维护 → 故障 ✗）。
    /// yzc: 返回是否真的转了故障
    /// </summary>
    private bool EnterFault(VehicleRuntime v, VehicleStateCause cause, string detail) {
        if (v.Life == Maintenance) {
            Raise(AlarmLevel.Warning, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} 处于维护（人工处置态），{detail}：不降级为故障，保持维护");
            return false;
        }
        return Transit(v, Fault, cause, detail);
    }

    // ==================== 人工迁移（§8.3.5、§8.13）====================

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】§8.3.5 / §8.13 人工退出（故障 / 维护 → 定位中）：只接受故障或维护车；带附加冻结格的拒绝——
    /// yzc: 冻结格只能由人工登记清除，不能被一次定位自洽洗掉
    /// </summary>
    private ManualResult ManualExit(VehicleRuntime v, string? op) {
        if (!VehicleStateRules.IsManualHold(v.Life))
            return RejectManual(v, Locating, VehicleStateCause.ManualExit, StateRejectKind.ManualPrecondition,
                                $"处于 {v.State}，不是故障 / 维护，拒绝“退出维护”", op);
        if (v.ExtraCells.Count > 0)
            return RejectManual(v, Locating, VehicleStateCause.ManualExit, StateRejectKind.ManualPrecondition,
                                $"带附加冻结格 {string.Join(",", v.ExtraCells.OrderBy(c => c))}，拒绝退出维护：请先到现场确认并人工登记位置（§8.13）", op);
        if (!Transit(v, Locating, VehicleStateCause.ManualExit, "人工退出维护", op)) return ManualResult.No("迁移被拒（见告警）");
        Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} 退出维护，等待定位确认");
        return ManualResult.Ok("已退出维护，等待定位确认");
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】§8.3.5 人工转维护：任何生命周期都可以（离线车转维护后仍保持不在线标志）；出待重评估清单等由迁移入口统一做</summary>
    private ManualResult ManualEnterMaintenance(VehicleRuntime v, string reason, string? op) {
        if (!Transit(v, Maintenance, VehicleStateCause.ManualEnterMaintenance, reason, op)) return ManualResult.No("迁移被拒（见告警）");
        Raise(AlarmLevel.Warning, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} 转维护：{WithOperator(reason, op)}");
        return ManualResult.Ok("已转维护");
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】§8.13 人工登记位置（任何生命周期都可以）。E-10 R5 两段式：
    /// yzc: ② 校验登记格可通行、未隔离、不在他车执行期占用内；
    /// yzc: ②′ 有路线 / 残余时向适配层发"作废全部命令"（InvalidateCommandsAsync）：
    /// yzc:     车型未声明 AsyncInvalidateAck → 调用返回即确认，立即提交；抛错即拒绝；
    /// yzc:     声明了 → 调用返回只代表已发出：车进"待确认登记"（置已请求取消，不再签发），收到同号确认事件后**重新校验**再提交，失败 / 超时（附录 A #39）拒绝；
    /// yzc: ③④ 提交见 CommitRegistration。任何一步不过，占用与状态都不变
    /// </summary>
    private ManualResult ManualRegisterPosition(VehicleRuntime v, int cell, string? op) {
        if (v.PendingRegistration is { } pr)
            return RejectManual(v, Locating, VehicleStateCause.ManualRegister, StateRejectKind.ManualPrecondition,
                                $"上一条人工登记（Cell{pr.Cell}，请求 {pr.RequestId}）正等适配层确认作废，请等确认或超时后再登记", op);
        if (ValidateRegisterCell(v, cell) is { } bad)
            return RejectManual(v, Locating, VehicleStateCause.ManualRegister, StateRejectKind.ManualPrecondition,
                                $"拒绝人工登记到 Cell{cell}：{bad}；占用与状态不变", op);
        if (v.Route == null && v.Residual == null) return CommitRegistration(v, cell, op);

        bool async = (v.Model.Devices & DeviceCapabilities.AsyncInvalidateAck) != 0;
        string requestId = $"INV{_clock.UtcNow:yyyyMMddHHmmssfff}-{++_invalidateSeq}-V{v.RmsId}";   // yzc: 含 UTC：重启后计数归零也不会与迟到的旧确认撞号
        try { WaitDevice(ct => _cmd.InvalidateCommandsAsync(v.RmsId, requestId, ct), "作废命令"); }   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
        catch (Exception ex) {
            return RejectManual(v, Locating, VehicleStateCause.ManualRegister, StateRejectKind.InvalidateNotConfirmed,
                                $"拒绝人工登记到 Cell{cell}：适配层作废命令{(async ? "发送失败" : "未确认")}（{ex.Message}），不能保证设备侧命令已全部作废；占用与状态不变", op);
        }
        if (!async) return CommitRegistration(v, cell, op);

        // yzc: 待确认：不再签发、规划视图永久投影、对后车算阻塞方异常（都由"已请求取消"表达）；占用与状态不变
        v.PendingRegistration = new PendingRegistration(requestId, cell, Now + _cfg.InvalidateAckTimeoutTicks, op);
        // yzc: 【章节10-Shk-指令与任务状态机】E-11："已请求取消"改为派生量（待确认登记本身即算）；路线同时经唯一入口置取消属性并同步落库——
        // yzc: 作废命令已发出，登记被拒 / 超时后路线仍是取消中（不续跑、跨重启保持），等停稳证据或再次登记。适配层已收到作废命令，不再另发取消
        if (v.Route != null) RequestRouteCancel(v, CancelMode.Immediate, RouteStateCause.ManualRegister, $"人工登记待确认（请求 {requestId}）", notifyAdapter: false);
        ClearPendingReeval(v);
        SetHold(v, null);
        _changeVersion++;
        string msg = $"已向适配层发出作废全部命令（请求 {requestId}），等确认后登记到 Cell{cell}（上限 {_cfg.InvalidateAckTimeoutTicks} 拍）";
        Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"车{v.RmsId} {msg}");
        return new ManualResult(ManualOutcome.Pending, msg, requestId);
    }

    private long _invalidateSeq;

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】§8.13 ② 登记格校验：可通行、未隔离、不在他车执行期占用内。通过返回 null</summary>
    private string? ValidateRegisterCell(VehicleRuntime v, int cell) {
        if (cell < 0 || cell >= _map.Cells.Count || _map.Cells[cell].Type == CellType.Wall) return $"Cell{cell} 不可通行";
        if (_ledger.IsQuarantined(cell)) return $"Cell{cell} 已被隔离";
        if (_vehicles.Values.FirstOrDefault(u => u != v && u.OccupiedCells().Contains(cell)) is { } other) return $"Cell{cell} 在车{other.RmsId} 的执行期占用内";
        return null;
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】§8.13 ③④ 人工登记提交（设备侧命令已确认作废之后）：先一次迁移到定位中（不经过空闲），
    /// yzc: 再结束路线（不改状态）、清残余 / 冻结格 / 车尾、写新最后确认位姿（位置组同步写，失败进 PersistFault 对账）、释放该车全部资源持有、
    /// yzc: 撤销排队 / 续程 / 进展
    /// </summary>
    private ManualResult CommitRegistration(VehicleRuntime v, int cell, string? op) {
        if (!Transit(v, Locating, VehicleStateCause.ManualRegister, $"人工登记位置 Cell{cell}", op)) return ManualResult.No("迁移被拒（见告警）");
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：经进终态的唯一入口 → 已取消（原因 = 人工登记）
        DeclareEndAll(v, RequestOutcome.Cancelled, $"人工登记位置 Cell{cell}");   // yzc: 【章节12-Shk-策略模块】E-13：路线 / 排队 / 续程里的请求全部按已取消结束
        if (v.Route != null) FinishRoute(v, v.Route.Poses[v.ConfirmedStep], RouteStatus.Cancelled, RouteStateCause.ManualRegister, $"人工登记位置 Cell{cell}");
        if (v.Residual != null) { _table.RemoveRoute(v.Residual.Route.RouteId); v.Residual = null; }
        v.SupersededRoutes.Clear();   // yzc: 【章节8.4-Shk-执行期占用】人工登记重置该车全部占用来源（收回规则④），旧路线链一并作废
        // yzc: E-10 待确认期间的"已请求取消"：E-11 起为派生量（待确认登记在确认事件里已清、路线已结束），无需再清
        ClearExtraCells(v);
        SetPending(v, null);                                   // yzc: 人工接管后原排队请求作废，由业务重新提交（编排层 #7：同步落库）
        ClearContinuation(v, "人工登记位置");                   // yzc: 避让模块（§9.2）：人工登记位置撤销临时退让的续程
        if (v.ReqProgress != null) SetReqProgress(v, null);    // yzc: 避让规格 §6.3：人工登记位置撤销原请求，进展记账一并结束
        v.LastConfirmed = new Pose(_map.LayerOf(cell), cell, _map.Cells[cell].DefaultAxis ?? v.LastConfirmed.Axis);   // shk：多层：层号按全局格号求（单层图恒为本层）【迁移方案§2.3.10】
        v.TailCells.Clear();
        ResetOrderBasis(v);   // yzc: 【章节6.3-Shk-位置事件】E-9：登记后排序基准 S/T 清零，与登记位置同一个位置组同步落库（§6.3 会话提供）
        // yzc: 人工登记的位置就是新的占用：位置组同步写；E-10 R2：失败不抛出（内存已是登记结果），进 PersistFault 按拍对账
        TryPersistSync(v, () => SaveProgress(v, sync: true), "人工登记位置组");
        ReleaseAllLeases(v);
        _changeVersion++;
        Raise(AlarmLevel.Info, AlarmKind.ManualAction, v.RmsId, $"人工登记车{v.RmsId} 在 Cell{cell}{(op != null ? $"（操作人 {op}）" : "")}，等待定位确认");
        return ManualResult.Ok($"已登记到 Cell{cell}，等待定位确认");
    }
    // yzc: 【章节8.1-Shk-资源类型】ReleaseAllLeases 在 SiteRuntime.Resources.cs（按账本"持有车"索引释放全部类别）

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】E-10 R5：适配层"作废全部命令"的确认事件（单写者队列里处理）。请求号对不上 = 迟到 / 已超时的旧确认，丢弃；
    /// yzc: 成功 → 重新校验登记格（等确认期间别的车可能占了它）后提交；失败 → 拒绝（"已请求取消"保留：车已在停，不再签发，等停稳证据或再次登记）
    /// </summary>
    private void OnCommandsInvalidated(VehicleCommandsInvalidated e) {
        if (!_vehicles.TryGetValue(e.RmsId, out var v)) return;
        if (v.PendingRegistration is not { } pr || pr.RequestId != e.RequestId) {
            Raise(AlarmLevel.Info, AlarmKind.StaleEvent, e.RmsId, $"车{e.RmsId} 作废确认 {e.RequestId} 不对应待确认的人工登记（迟到或已超时），已丢弃");
            return;
        }
        v.PendingRegistration = null;
        _changeVersion++;
        if (!e.Success)
            RejectManual(v, Locating, VehicleStateCause.ManualRegister, StateRejectKind.InvalidateNotConfirmed,
                         $"拒绝人工登记到 Cell{pr.Cell}：适配层报告作废失败（{e.Detail ?? "无说明"}）；占用与状态不变", pr.Operator);
        else if (ValidateRegisterCell(v, pr.Cell) is { } bad)
            RejectManual(v, Locating, VehicleStateCause.ManualRegister, StateRejectKind.ManualPrecondition,
                         $"拒绝人工登记到 Cell{pr.Cell}：确认到达时复核不通过（{bad}）；占用与状态不变", pr.Operator);
        else
            CommitRegistration(v, pr.Cell, pr.Operator);
        Reevaluate();
    }

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】E-10 R5：待确认登记超时（附录 A #39）→ 拒绝，占用与状态不变（每拍扫，恢复期也扫）</summary>
    private void ScanPendingRegistrations(int now) {
        foreach (var v in _vehicles.Values.Where(x => x.PendingRegistration != null && now >= x.PendingRegistration.DeadlineTick).ToList()) {
            var pr = v.PendingRegistration!;
            v.PendingRegistration = null;
            _changeVersion++;
            RejectManual(v, Locating, VehicleStateCause.ManualRegister, StateRejectKind.InvalidateNotConfirmed,
                         $"拒绝人工登记到 Cell{pr.Cell}：{_cfg.InvalidateAckTimeoutTicks} 拍内没有收到适配层作废确认（请求 {pr.RequestId}）；占用与状态不变，请核实设备后重新登记", pr.Operator);
        }
    }

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】E-10 R3 §8.13：离线超时转维护——定位中且不在线超过附录 A #38 → 经迁移入口转维护（原因 OfflineTimeout）。
    /// yzc: 只在运行期扫（恢复期的离线由恢复超时处理）；按 UTC 计（离线起点进状态写组，跨重启连续）
    /// </summary>
    private void ScanOfflineTimeout() {
        var utc = _clock.UtcNow;
        foreach (var v in _vehicles.Values.Where(x => VehicleStateRules.OfflineTimedOut(x.Life, x.Online, x.OnlineSinceUtc, utc,
                                                         _cfg.OfflineMaintenanceTicks, _map.TickMs)).ToList()) {
            int ticks = (int)((utc - v.OnlineSinceUtc).TotalMilliseconds / _map.TickMs);
            if (Transit(v, Maintenance, VehicleStateCause.OfflineTimeout, $"失联 {ticks} 拍（阈值 {_cfg.OfflineMaintenanceTicks}）"))
                Raise(AlarmLevel.Warning, AlarmKind.VehicleOffline, v.RmsId,
                      $"车{v.RmsId} 失联 {ticks} 拍超过阈值 {_cfg.OfflineMaintenanceTicks}，转维护：上线后不自动恢复，需人工确认（退出维护或登记位置）");
        }
    }
}
