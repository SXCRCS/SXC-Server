// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Recovery.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: v0.7A 重启重建（方案 §8.5A、§8.9）：落库辅助 + Recover 入口 + 恢复期结束判定。
// yzc: 原则只有一条——"扩大或保持占用"的输入先同步落库再生效，"缩小占用"的输入可异步；
// yzc: 这样库里的每一项要么准确、要么偏大，重建出来的占用 ⊇ 崩溃前的真实占用（宁可多占，不能少占）。
public sealed partial class SiteRuntime {

    private int _recoveryStartTick;

    // ==================== 落库辅助 ====================

    /// <summary>
    /// yzc: 编排层 #16：位置组原子写——已确认步（带路线号）、车尾格、残余、最后确认位姿一次写成，版本单调加一。
    /// yzc: 扩大或保持占用（注册、生成残余、结束路线、人工登记、空闲车移动）同步写；只缩小占用（确认推进、残余推进 / 清除）可异步写，
    /// yzc: 存储按版本丢弃晚到的旧写，异步写不会覆盖之后的同步写，也不会出现"步号写成、车尾没写"的半成功
    /// </summary>
    // shk：线 B：位置组写改为整行快照写（Kind=Progress），同步 / 异步属性不变【迁移方案§2.3.8】
    private void SaveProgress(VehicleRuntime v, bool sync) {
        var task = SaveVehicleTask(v, VehicleWriteKind.Progress);
        if (sync) WaitStore(task, "位置组");   // shk：同步写限时等待，超时按写失败走调用点的 PersistFault 出口【迁移方案§5-C-2】
        else ObserveAsyncWrite(task, v.RmsId, "位置组");   // yzc: 【章节8.4-Shk-执行期占用】S5：异步写失败入观测队列，Pump 里补写
    }

    /// <summary>
    /// shk：按当前内存组装整行单车快照（版本加一），取代原 BuildProgressRecord 与各分组写的参数【迁移方案§2.3.8 / v0.4 §10.2-1】。
    /// shk：只有状态列例外：取最近一次写成的状态写组 PersistedStateRecord（状态只由状态写组 / 对账写组改变；状态写组写失败时内存照常迁移、
    /// shk：库里在对账前保持旧写组——与改造前"其它组不碰状态"的语义一致）。其余字段一律取内存现值：内存先于库只会让库里偏新，不会少占
    /// </summary>
    private VehicleSnapshot BuildSnapshot(VehicleRuntime v) {
        var rec = v.PersistedStateRecord;
        return new VehicleSnapshot(
            v.RmsId, v.ModelId, v.TimingMultiplier,
            rec?.State ?? v.State,
            v.LastConfirmed,
            v.Route,
            v.Route != null && v.GrantedStep >= 0 ? new StepMark(v.Route.RouteId, v.GrantedStep) : null,
            v.Route != null && v.ConfirmedStep >= 0 ? new StepMark(v.Route.RouteId, v.ConfirmedStep) : null,
            v.Residual is { } r ? new ResidualRecord(r.Route, r.Confirmed, r.Granted) : null,
            v.ExtraCells.OrderBy(c => c).ToList(),
            v.TailCells.OrderBy(c => c).ToList(),
            v.Continuation,
            ++v.SnapshotVersion,
            v.Pending,
            v.ReqProgress,
            v.Command,
            v.CommitVersion,
            v.Height, v.Load,
            rec,
            ClosingRouteId: v.IsClosing ? v.Route!.RouteId : null,   // yzc: 【章节8.4-Shk-执行期占用】S2：收尾中标记派生自 IsClosing，与水位同组写（不新增车辆字段）
            OrderBasis: v.OrderBasis,   // yzc: 【章节6.3-Shk-位置事件】E-9：排序基准与水位同一快照写（§8.6 位置组）
            RouteState: v.RouteState,   // yzc: 【章节10-Shk-指令与任务状态机】E-11：路线状态记录（活跃路线的状态 / 收尾意图 / 取消属性，或最近一条终态）随位置组写
            LastEndedRequestId: v.LastEndedRequestId, LastEndedOutcome: v.LastEndedOutcome, LastCompletedRequestId: v.LastCompletedRequestId,
            ModelVersion: v.Model.ModelVersion,
            StateBeforeFreeze: v.StateBeforeFreeze,
            CompletionSeen: v.CompletedReported,
            LastConfirmedAtUtc: TickToUtc(v.ConfirmedAtTick),
            LastOperationId: v.LastOperationId,
            Generation: v.Generation);
    }

    /// <summary>shk：拍号换算回 UTC（拍起点）：最后确认时刻等只在内存记拍号的量落库时用（拍号原点跨重启会变，库里只存 UTC）【迁移方案§2.3.8】</summary>
    private DateTime TickToUtc(int tick) => _origin.AddMilliseconds(tick * _map.TickMs);

    /// <summary>shk：拍号 → UTC（对外）：派车执行器的拍号与内核同源，作业库落库计时经它换成 UTC【迁移方案§2.3.12 E-2】</summary>
    public DateTime UtcOfTick(int tick) => TickToUtc(tick);

    /// <summary>shk：UTC → 拍号（对外）：作业库启动加载时把库里的 UTC 计时换回本次进程的拍号（拍号原点每次启动重置）【迁移方案§2.3.12 E-2】</summary>
    public int TickOfUtc(DateTime utc) => (int)Math.Floor((utc - _origin).TotalMilliseconds / _map.TickMs);

    /// <summary>
    /// shk：唯一的车辆写：组装整行快照（with 带出"先落库后改内存"的待生效新值）→ 交存储。带操作身份时快照的 LastOperationId 记成本次操作号，
    /// shk：内存的 LastOperationId 由调用方在同步写成功后更新（OnOpPersisted）。返回存储任务，同步 / 异步由调用方决定【迁移方案§2.3.8】
    /// </summary>
    private Task SaveVehicleTask(VehicleRuntime v, VehicleWriteKind kind, Func<VehicleSnapshot, VehicleSnapshot>? with = null,
                                 KernelOperation? op = null, IReadOnlyList<string>? deleteRouteIds = null) {
        var snap = BuildSnapshot(v);
        if (with != null) snap = with(snap);
        if (op != null) snap = snap with { LastOperationId = op.OperationId };
        return _store.SaveVehicleAsync(new VehicleWrite(snap, kind, op, deleteRouteIds));
    }

    /// <summary>shk：带操作身份的写已写成：内存记下最近操作号（之后的整行快照都带它，对应 v0.4 vehicle_runtime.last_operation_id）【迁移方案§2.3.8】</summary>
    private static void OnOpPersisted(VehicleRuntime v, KernelOperation? op) { if (op != null) v.LastOperationId = op.OperationId; }

    /// <summary>
    /// yzc: 编排层 #15：把一台车当前的内存状态整组重写到库（落库失败后的补偿、冻结期间的对账）。任何一步抛异常即上抛，由调用方冻结 / 重试。
    /// yzc: staleRouteId = 库里可能已写入、内存里已不存在的新路线号：内存仍有旧路线时先写回旧路线（覆盖），再删掉这条残留记录
    /// shk：线 B：原来逐组十来次写（路线 / 已许可步 / 删残留路线 / 位置组 / 冻结格 / 续程 / 排队 / 进展 / 待发命令 / 状态写组 / 载货）合并为一次整行快照写
    /// shk：（Kind=Reconcile，一个事务：全成或全不成），状态列用内存当前状态写组；随后照旧把待写的释放墓碑写成 Released【迁移方案§2.3.8】
    /// </summary>
    private void PersistVehicleAll(VehicleRuntime v, string? staleRouteId, string reason) {
        // yzc: 写组核对不了时内存已回滚到旧命令（旧提交版本），而库里可能已是新版本命令；库按版本条件更新会把旧命令当晚到写丢弃，
        // yzc: 留下那条不存在的新路线的命令（重启误报）。对账写回时把旧命令的版本抬到当前提交版本（已烧号），保证覆盖成功
        if (v.Command is { } pc && pc.CommitVersion < v.CommitVersion) v.Command = pc with { CommitVersion = v.CommitVersion };
        // yzc: 【章节8.3-Shk-车辆状态机】对账重写当前状态写组（不删软预约）；E-10 R2：带上写失败暂存的被删路线号，写成即清
        var stateRecord = CurrentStateRecord(v);
        var stale = staleRouteId != null && staleRouteId != v.Route?.RouteId ? new[] { staleRouteId } : null;
        WaitStore(SaveVehicleTask(v, VehicleWriteKind.Reconcile, s => s with { StateRecord = stateRecord, State = stateRecord.State }, deleteRouteIds: stale),
                  "整车对账重写");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        v.PersistedStateRecord = stateRecord;
        OnStateRecordReconciled(v);
        // yzc: 编排层 #6：许可落库失败时内存已回退的租约——水位已写回之后才把它们写成"已释放"（不盲删：水位未知时多占的资源要留着）
        foreach (var rel in v.PendingLeaseReleases.ToList()) {
            WaitStore(_store.SaveLeaseAsync(rel), "SaveLeaseAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
            v.PendingLeaseReleases.Remove(rel);
        }
    }

    /// <summary>yzc: 附加冻结格落库：增加（扩大占用）必须同步；清空（缩小占用）可异步</summary>
    // shk：线 B：改为整行快照写（Kind=ExtraCells）【迁移方案§2.3.8】
    private void SaveExtraCells(VehicleRuntime v, bool sync) {
        var task = SaveVehicleTask(v, VehicleWriteKind.ExtraCells);
        if (sync) WaitStore(task, "附加冻结格");   // shk：同步写限时等待【迁移方案§5-C-2】
        else ObserveAsyncWrite(task, v.RmsId, "附加冻结格");   // yzc: 【章节8.4-Shk-执行期占用】S5：异步写失败入观测队列
    }

    /// <summary>yzc: 清空附加冻结格（定位自洽、人工登记位置）；原来就没有则不写库</summary>
    private void ClearExtraCells(VehicleRuntime v) {
        if (v.ExtraCells.Count == 0) return;
        v.ExtraCells.Clear();
        SaveExtraCells(v, sync: false);
    }

    // ==================== 重启重建 ====================

    /// <summary>
    /// yzc: 进程重启后由宿主在注册任何车之前调用一次（方案 §8.9）：
    /// yzc: ① 从 IKernelStore 加载全部车辆、Route、水位、残余、附加冻结格与未释放的资源账本；
    /// yzc: ② 软预约不落库，预约表保持为空；场地转 Recovering，不签发任何许可；
    /// yzc: ③ 故障 / 维护车保持原状态等人工，其余车一律进"定位中"，占用冻结为库里的范围（ConfirmedStep 偏旧只会偏大）；
    /// yzc: ④ 之后每台车的第一条 Confirmed 走 HandleLocating 判自洽；全部有结论或超时后由 Pump 转 Running（TryFinishRecovery）。
    /// </summary>
    public void Recover() => Run(RecoverGuarded);

    /// <summary>yzc: 【章节13-编排层】重启重建的异步形式（投递进单写者收件箱，不阻塞调用线程）</summary>
    public Task RecoverAsync() => RunAsync<object?>(() => { RecoverGuarded(); return null; }, null, nameof(Recover));

    // shk：恢复失败的场地处于"半重建"状态，此标志为真时拒绝除 Recover 以外的全部写入、许可问询一律回 NotReady（fail-closed），只能修正后重新 Recover【迁移方案§5-C-9】
    private volatile bool _recoveryFailed;

    /// <summary>
    /// shk：带失败保护的重启重建：RecoverCore 中途抛异常（如库里有未注册车型）时，清空已半重建的内存（不留半套占用参与判定），
    /// shk：置 fail-closed 标志并发 Critical 告警，异常照常抛给宿主；修正配置后再次调用 Recover 成功即自动解除【迁移方案§5-C-9】
    /// </summary>
    private void RecoverGuarded() {
        try {
            RecoverCore();
            _recoveryFailed = false;
        } catch (Exception ex) {
            _recoveryFailed = true;
            _vehicles.Clear(); _table.Clear(); _ledger.Clear(); _lastEdges.Clear(); _cycleRegistry.Clear();
            Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null, $"重启重建失败，内核已 fail-closed（拒绝写入与许可，需修正后重新 Recover）：{ex.Message}");
            throw;
        }
    }

    private void RecoverCore() {
        AcquireWriter();   // shk：重建第一步取场地写权（令牌加一）：之后旧实例的迟到写一律被存储拒绝【v0.4 §10.4-1】
        var data = WaitStore(_store.LoadAsync(), "LoadAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        _vehicles.Clear(); _table.Clear(); _ledger.Clear(); _lastEdges.Clear(); _cycleRegistry.Clear();   // yzc: 【章节9.2-Shk-死锁与活性】环登记簿随重建清空
        foreach (var lease in data.Leases) _ledger.Restore(lease);

        int now = Now;
        foreach (var sv in data.Vehicles) {
            // yzc: 车型缺失时宁可不启动：跳过这台车等于丢掉它的占用（少占），所以直接抛异常交给宿主处理
            if (!_models.TryGetValue(sv.ModelId, out var model))
                throw new InvalidOperationException($"重启重建失败：车{sv.RmsId} 的车型 {sv.ModelId} 未注册，不能在缺少其占用的情况下启动");
            var v = new VehicleRuntime {
                RmsId = sv.RmsId, ModelId = sv.ModelId, Model = model, TimingMultiplier = sv.TimingMultiplier,
                LastConfirmed = sv.LastConfirmed, ConfirmedAtTick = now, HoldSinceTick = now, LastGrantTick = now,
                SnapshotVersion = sv.Version,   // yzc: 编排层 #16：位置组版本接着库里的往上编，重启后的写入不会被当成旧写丢弃   // shk：线 B 改为整行快照版本【迁移方案§2.3.8】
                // shk：线 B 补齐的整行快照字段随车还原：最近操作号、冻结前对外状态、最近写成的状态写组、规划代次、"Completed 已先到"（D-3）【迁移方案§2.3.8】
                LastOperationId = sv.LastOperationId, StateBeforeFreeze = sv.StateBeforeFreeze, PersistedStateRecord = sv.StateRecord,
                Generation = sv.Generation, CompletedReported = sv.CompletionSeen,
            };
            RestoreWatermarks(v, sv, now);
            RestoreOrderBasis(v, sv);   // yzc: 【章节6.3-Shk-位置事件】E-9：排序基准随位置组恢复（重投的旧事件在 F1 丢弃）
            // shk：请求墓碑随车还原：同号再提交在重启后仍按"已完成幂等 / 已结束拒绝"处理（缺口 G-4）【v0.4 §4.3】
            v.LastEndedRequestId = sv.LastEndedRequestId;
            v.LastEndedOutcome = sv.LastEndedOutcome;
            v.LastCompletedRequestId = sv.LastCompletedRequestId;
            if (v.AwaitsStopEvidence) { v.ClosingSinceTick = now; v.ClosingEvidenceRequested = false; }   // yzc: 【章节8.4-Shk-执行期占用】S2：收尾中重建，收尾计时从重建时刻起算（E-11：取消中同口径）
            foreach (var c in sv.ExtraCells) v.ExtraCells.Add(c);
            foreach (var c in sv.TailCells) v.TailCells.Add(c);   // yzc: UpdateKUn D-1：车尾格随车重建
            v.Continuation = sv.Continuation;   // yzc: 避让模块（B-32）：临时退让续程随车重建，退让走完后照常续原终点
            v.Height = sv.Height; v.Load = sv.Load;   // yzc: 载货补全：高度 / 载货随车重建，重启后载货车仍按载货规则规划
            v.Pending = sv.Pending;             // yzc: 编排层 #7：普通排队请求随车重建，原定序键（含首次提交 UTC）不变
            // yzc: 避让规格 §16.2 / §16.4 / §16.5：请求进展、待发命令、提交版本随车重建（期限按 UTC 存，重启不延长）
            v.ReqProgress = sv.RequestProgress;
            // yzc: 【章节12-Shk-策略模块】E-13：旧数据里只剩进展记账、已不在任何执行槽的请求（E-13 之前路线失败后留下的死请求）
            // yzc: → 重建时按失败结束（不当成实现缺陷 Dropped），本次 Recover 收尾的清扫统一出口
            if (v.ReqProgress?.RequestId is string orphanReq && !SlotRequestIds(v).Contains(orphanReq))
                DeclareEnd(v, orphanReq, RequestOutcome.Failed, null, "重建：请求只剩进展记账、已无执行槽（重启前承载它的路线已结束未完成）");
            v.Command = sv.Command;
            // yzc: 【章节10-Shk-指令与任务状态机】E-11：属于已结束路线（位置组记了终态）的未决命令已无意义——结束写组没写完时它还留在库里，不能当"不属于当前路线的未决命令"置待人工
            if (v.Route == null && v.RouteState is { } ls && RouteStateRules.IsTerminal(ls.Status) && v.Command is { } oc && oc.RouteId == ls.RouteId && oc.Status is DispatchStatus.Prepared or DispatchStatus.Unknown) v.Command = null;
            v.CommitVersion = sv.CommitVersion;
            // yzc: 【章节8.2-Shk-两层占用】资源持有不再挂到车上：账本按持有车索引就是唯一来源（见 ReconcileAllLeases）

            // yzc: 【章节8.3-Shk-车辆状态机】§8.3.2 重建初始化：故障 / 维护是人工处置态，重启不改变；其余（空闲、作业中、离线、定位中）一律定位中、在线（§8.11 ②），
            // yzc: 恢复超时仍无确认再置不在线。空闲 / 作业中不从库里的状态值还原，由路线记录派生
            // yzc: 【章节8.3-Shk-车辆状态机】优先按状态写组还原（旧数据没有写组时按对外状态兜底）：人工处置态连同原因与进入时刻原样保留，
            // yzc: 故障时长跨重启连续计（§8.13 处置界面）；其余一律定位中、在线
            // yzc: 【章节8.3-Shk-车辆状态机】E-10 R7：判定规则抽成纯函数 VehicleStateRules.Rebuild——写组自身不一致（生命周期与对外投影一个说人工态一个不说、
            // yzc: 违反不变量、进入时刻在未来）一律按更保守的一方重建并报 Critical，不让故障车被重建成定位中后自洽洗白
            var dec = VehicleStateRules.Rebuild(sv.StateRecord, sv.State, _clock.UtcNow);
            _vehicles[v.RmsId] = v;
            InitLife(v, dec.Life, online: true, VehicleStateCause.Rebuilt, "重启重建", keepCause: dec.KeepCause, sinceUtc: dec.SinceUtc, keepDetail: dec.Detail);
            v.RestoredOfflineSinceUtc = dec.OfflineSinceUtc;   // yzc: E-10 R3：库里为不在线的车，恢复超时置离线时沿用原离线起点（离线超时跨重启连续）
            foreach (var issue in dec.Issues)
                Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId, $"车{v.RmsId} 重启核对：{issue}");
            CheckRecoveredLinks(v, now);
        }

        // yzc: 编排层 #17：路线号由存储的持久序列分配（NewRouteId），不再从库里存活记录取最大序号接着编——
        // yzc: 那只能避开仍留存的路线，记录删净后会从 R1 重编、复用历史号，迟到的旧事件会被当成新路线的输入（少占）

        // yzc: 【章节8.1-Shk-资源类型】§8.11 ①：占用重建完成后立即按释放规则扫一遍——清掉"写了资源、没写许可步"的多余持有、
        // yzc: 异步释放丢失留下的持有；持有车不在库里的无主租约释放并告警
        ReconcileAllLeases();

        _runState = SiteRunState.Recovering;
        _recoveryStartTick = now;
        _changeVersion++;
        Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, null,
            $"重启重建：载入 {_vehicles.Count} 台车（带 Route {_vehicles.Values.Count(x => x.Route != null)} 台，" +
            $"带残余 {_vehicles.Values.Count(x => x.Residual != null)} 台，收尾中 {_vehicles.Values.Count(x => x.IsClosing)} 台，带附加冻结格 {_vehicles.Values.Count(x => x.ExtraCells.Count > 0)} 台）、" +
            $"{_ledger.All.Count} 条资源账本；场地恢复中，暂停签发许可，等待各车首条位置确认");
    }

    /// <summary>
    /// yzc: 还原步序水位：只采用 RouteId 与当前 Route 匹配的记录；不匹配或缺失按第 0 步（新 Route 下发时 G=0 已同步落库，
    /// yzc: 缺失只可能发生在"落库 Route 之后、落库 G=0 之前"崩溃，此时第 0 步正是车所在格）。C 夹在 [0, G] 内。
    /// yzc: 最后确认格取占用内最早的一格（残余段优先），保证"最后确认格 ∈ 自身占用"。
    /// yzc: 【章节10-Shk-指令与任务状态机】E-11：路线状态按纯函数 RouteStateRules.Rebuild 还原（含收尾意图、取消属性；ClosingRouteId 冗余字段取更保守一方）。
    /// yzc: 位置组已记本路线终态、库里路线记录却还在 = 结束写组崩在"写位置组"与"删路线"之间：位置组是权威（先写的、含停稳位姿），
    /// yzc: **补完删除**（删路线记录、清它的待发命令），路线不复活——原实现按"已确认步不匹配 → 第 0 步"把它还原成已下发，占用扩大且恢复后续跑（已完成 / 已取消的作业被重做）
    /// </summary>
    private void RestoreWatermarks(VehicleRuntime v, VehicleSnapshot sv, int now) {
        // shk：D-2：拍窗不落库（v0.4 §3.3），从数据库加载的路线没有窗口——补 [当前拍, 永久) 窗口（规划视图按永久占用投影，宁可多占）；
        // shk：内存库原样保留旧窗口（窗口数与步数相符），不走这里，回归行为不变【迁移方案§2.3.8 D-2】
        sv = sv with { Route = WithStandInWindows(sv.Route, now), Residual = sv.Residual is { } rs0 ? rs0 with { Route = WithStandInWindows(rs0.Route, now)! } : null };
        var dec = RouteStateRules.Rebuild(sv.RouteState, sv.ClosingRouteId, sv.Route?.RouteId, _clock.UtcNow);
        foreach (var issue in dec.Issues)
            Raise(AlarmLevel.Warning, AlarmKind.RecoveryInconsistent, v.RmsId, $"车{v.RmsId} 重启核对：{issue}");
        if (dec.EndedButRouteKept && sv.Route is { } ended) {
            Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, v.RmsId,
                  $"车{v.RmsId} 重启核对：路线 {ended.RouteId} 已在位置组记终态 {dec.State!.Status}，路线记录却还在（结束写组未写完），按位置组补完删除，路线不复活");
            try {
                // shk：线 B：补完删除改为一次整行快照写（Kind=RecoveryFix）：用库里读出的快照改写（此时内存车还没建完，不能用内存组装）——
                // shk：去掉当前路线引用与它的水位、清掉属于它的未决命令、删除路线行；版本接着库里的往上编【迁移方案§2.3.8】
                bool clearCmd = sv.Command is { } cmd && cmd.RouteId == ended.RouteId && cmd.Status is DispatchStatus.Prepared or DispatchStatus.Unknown;
                var fix = sv with { Version = ++v.SnapshotVersion, Route = null, Granted = null, Confirmed = null, ClosingRouteId = null,
                                    Command = clearCmd ? null : sv.Command };
                WaitStore(_store.SaveVehicleAsync(new VehicleWrite(fix, VehicleWriteKind.RecoveryFix, DeleteRouteIds: new[] { ended.RouteId })), "补完删除");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
            } catch (Exception ex) {
                // yzc: 删不掉也不复活：内存按位置组（无路线）重建；残留记录交落库待对账删除
                v.PersistFaulted = true; v.PersistFaultSinceTick = now; v.PersistRetryTick = now; v.PersistStaleRouteId = ended.RouteId;
                Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId, $"车{v.RmsId} 补完删除路线 {ended.RouteId} 失败（{ex.Message}），转落库待对账");
            }
            v.ApplyRouteState(dec.State, now);
        } else if (sv.Route is { } route) {
            int g = sv.Granted is { } gm && gm.RouteId == route.RouteId ? gm.Step : 0;
            int c = sv.Confirmed is { } cm && cm.RouteId == route.RouteId ? cm.Step : 0;
            g = Math.Clamp(g, 0, route.LastStep);
            c = Math.Clamp(c, 0, g);
            v.Route = route; v.ConfirmedStep = c; v.GrantedStep = g;
            // yzc: 【章节8.4-Shk-执行期占用】S2：收尾中还原为收尾中，已作废的路线不复活；【章节10-Shk-指令与任务状态机】E-11：取消属性同样还原（不续跑）
            v.ApplyRouteState(dec.State, now);
            v.LastConfirmed = route.Poses[c];
        } else {
            v.ApplyRouteState(dec.State, now);   // yzc: 【章节10-Shk-指令与任务状态机】无路线：保留最近一条终态记录（快照 / 重报终态对照）
        }
        if (sv.Residual is { } rr) {
            int rg = Math.Clamp(rr.GrantedStep, 0, rr.Route.LastStep);
            int rc = Math.Clamp(rr.ConfirmedStep, 0, rg);
            v.Residual = new ResidualRoute { Route = rr.Route, Confirmed = rc, Granted = rg };
            v.LastConfirmed = rr.Route.Poses[rc];
        }
    }

    /// <summary>
    /// shk：D-2：路线没有拍窗（从数据库加载：窗口数与步数不符）时补每步 [当前拍, 永久) 窗口——规划视图 / 许可按永久占用投影（宁可多占），
    /// shk：恢复结束后照常从已许可步重规划。窗口数与步数相符（内存库保留的旧窗口）原样返回【迁移方案§2.3.8 D-2 / v0.5 §3.3】
    /// </summary>
    private static Route? WithStandInWindows(Route? r, int now) {
        if (r == null || r.Reservations.Count == r.Poses.Count) return r;
        return r with { Reservations = r.Poses.Select(p => new CellWindow(p.Layer, p.CellIdx, now, Tick.Forever)).ToList() };
    }

    /// <summary>
    /// yzc: 恢复期结束判定（每拍）：所有车都有结论（不在"定位中"）或超过 RecoveryTimeoutTicks。
    /// yzc: 超时仍未上报的车按离线冻结（占用不缩小，之后上线照常走定位）。转 Running 后，作业中且还有未许可步的车
    /// yzc: 排队从 GrantedStep 重规划（按统一优先序依次提交新软预约），同一拍内由 RetryPendingMoves 执行。
    /// </summary>
    private void TryFinishRecovery(int now) {
        bool allConcluded = _vehicles.Values.All(v => v.State != VehicleState.Locating);
        if (!allConcluded && now - _recoveryStartTick < _cfg.RecoveryTimeoutTicks) return;

        foreach (var v in _vehicles.Values.Where(v => v.State == VehicleState.Locating).ToList()) {
            // yzc: 【章节8.3-Shk-车辆状态机】只改在线性（对外 = 离线），生命周期仍为定位中；E-10 R3：重启前就失联的车沿用库里的离线起点（离线超时连续计）
            SetOnline(v, false, VehicleStateCause.RecoveryTimeout, "恢复期内无位置上报，按离线冻结", v.RestoredOfflineSinceUtc);
            Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, v.RmsId,
                $"车{v.RmsId} 在恢复期 {_cfg.RecoveryTimeoutTicks} 拍内没有上报位置，按离线处理，占用冻结不释放");
        }
        foreach (var v in _vehicles.Values) v.RestoredOfflineSinceUtc = null;   // yzc: E-10 R3：只在恢复期结束这一刻用一次
        _runState = SiteRunState.Running;
        foreach (var v in _vehicles.Values) QueueReplanIfNoReservations(v);
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：重启前已请求取消的路线（取消属性随位置组落库）——不续跑，恢复结束时按原方式再发一次取消（幂等），
        // yzc: 要停稳证据；调用失败只告警，之后由"等停稳证据滞留"再要
        foreach (var v in _vehicles.Values.Where(x => x.CancelPending && x.PendingRegistration == null).ToList()) {
            try { WaitDevice(ct => _cmd.CancelRouteAsync(v.RmsId, v.RouteState!.CancelMode!.Value, ct), "取消路线"); }   // shk：限时调用设备端口，超时按结果未知走既有出口【迁移方案§5-C-1】
            catch (Exception ex) { Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, v.RmsId, $"车{v.RmsId} 重启后补发取消失败：{ex.Message}"); }
        }
        _changeVersion++;
        Raise(AlarmLevel.Info, AlarmKind.KernelRecovery, null, $"重启恢复完成（用时 {now - _recoveryStartTick} 拍），场地恢复运行");
    }

    /// <summary>
    /// yzc: 作业中的车，其 Route 在预约表里没有窗口（重启后软预约为空）且还有未许可的步 → 排队从 GrantedStep 重规划到原终点。
    /// yzc: 已许可到终点的车不必重规划：它的剩余格按永久占用投影（PlanningView 规则②），到达后自然结束。
    /// yzc: 恢复期内只登记不执行，转 Running 后由 RetryPendingMoves 按统一优先序执行；车被覆盖重发时残余段照常生成并同步落库。
    /// </summary>
    private void QueueReplanIfNoReservations(VehicleRuntime v) {
        if (v.State != VehicleState.Working || v.Route is not { } r || v.Pending != null) return;
        // yzc: 【章节8.4-Shk-执行期占用】S2：收尾中只等停稳证据，不续跑（重启还原的收尾中路线已在设备上作废）；
        // yzc: 【章节10-Shk-指令与任务状态机】E-11：已请求取消同理——原来取消请求不落库，重启后被取消的作业在这里按路线作业上下文续跑复活
        if (v.AwaitsStopEvidence || v.CancelRequested) return;
        if (_table.HasRoute(r.RouteId) || v.GrantedStep >= r.LastStep) return;
        // yzc: 重启核对已置待人工（临时路线与续程对不上、未决命令不属于当前路线等）的请求不自动续跑，占用按永久投影保持，等人工
        if (IsManualRequired(v)) return;
        // yzc: 临时退让路线与续程对不上时，即使没有续程 / 进展记录可挂待人工标记，也不能按临时路线自动续跑
        if (r.Purpose == RoutePurpose.TemporaryEvasion && v.Continuation?.TempRouteId != r.RouteId) return;
        // yzc: 编排层 #7/#12：续跑沿用路线上持久化的作业上下文（完整定序键），不再用"默认键 + 恢复当前拍"重建；
        // yzc: 缺键（旧数据）不退化为车号序：告警等人工，路线照常按永久占用投影
        if (r.Job is not { } job) {
            Raise(AlarmLevel.Critical, AlarmKind.KernelRecovery, v.RmsId, $"车{v.RmsId} 路线 {r.RouteId} 缺少作业上下文，不能自动续跑，需人工处理");
            return;
        }
        // yzc: 避让规格 §16.4：续跑沿用原路线用途（临时退让路线重启后仍是临时退让，不能变成业务移动）
        SetPending(v, NewPending(r.Poses[r.LastStep].CellIdx, job, RouteFailReason.None, r.Purpose));
        _changeVersion++;
    }

    /// <summary>
    /// yzc: 避让规格 §16.4 / §16.5 重启核对：
    /// yzc: ① 临时退让路线必须有续程记录且续程的当前临时路线号就是它；对不上 → Critical，请求置待人工，占用保持（不推断原终点、不随意续跑）；
    /// yzc: ② 当前路线的待发命令还是 Prepared / Unknown（写组成了但发送没确认）→ 先进"下发结果未知"冻结，从本拍起按同一路线号重发对账，确认前不签新增许可；
    /// yzc: ③ 待发命令属于别的路线且结果未知 → Critical（那条路线可能已在执行），待人工
    /// </summary>
    private void CheckRecoveredLinks(VehicleRuntime v, int now) {
        if (v.Route is { Purpose: RoutePurpose.TemporaryEvasion } tr && (v.Continuation == null || v.Continuation.TempRouteId != tr.RouteId)) {
            Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId,
                  $"车{v.RmsId} 重启核对：临时退让路线 {tr.RouteId} 与续程记录（{v.Continuation?.TempRouteId ?? "无"}）对不上，占用保持，请求置待人工");
            if (v.Continuation is { } c0) v.Continuation = c0 with { ManualRequired = true };
            if (v.ReqProgress is { } p0) v.ReqProgress = p0 with { Exhausted = true };
            PersistLinkFlags(v);
        }
        if (v.Command is { } cmd && cmd.Status is DispatchStatus.Prepared or DispatchStatus.Unknown) {
            if (v.Route?.RouteId == cmd.RouteId) {
                v.DispatchUnknown = true;   // yzc: 【章节10-Shk-指令与任务状态机】E-11：独立冻结原因
                v.DispatchUnknownSinceTick = now;
                v.DispatchRetryTick = now;
                Raise(AlarmLevel.Warning, AlarmKind.KernelRecovery, v.RmsId,
                      $"车{v.RmsId} 重启核对：路线 {cmd.RouteId} 的下发{(cmd.Status == DispatchStatus.Prepared ? "尚未确认发出" : "结果未知")}，先按同一路线号重发对账，确认前不签新增许可");
            } else {
                Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId,
                      $"车{v.RmsId} 重启核对：待发命令 {cmd.CommandId}（路线 {cmd.RouteId}，{cmd.Status}）不属于当前路线 {v.Route?.RouteId ?? "无"}，那条路线可能已在执行，待人工");
                // yzc: 与“临时路线对不上”同口径：请求置待人工，停止自动续跑 / 重试，占用保持（原来只告警，恢复后仍会自动续跑）
                if (v.Continuation is { } c1) v.Continuation = c1 with { ManualRequired = true };
                if (v.Pending is { } p1) v.Pending = p1 with { ManualRequired = true };
                if (v.ReqProgress is { } p2) v.ReqProgress = p2 with { Exhausted = true };
                PersistLinkFlags(v);
            }
        }
    }

    /// <summary>yzc: 把续程 / 进展上的待人工标记写库（写失败只告警：内存已经是更保守的状态）</summary>
    private void PersistLinkFlags(VehicleRuntime v) {
        try {
            // shk：线 B：续程 / 进展 / 排队三次写合并为一次整行快照写（内存已是带待人工标记的新值）【迁移方案§2.3.8】
            WaitStore(SaveVehicleTask(v, VehicleWriteKind.Continuation), "SaveContinuationAsync");   // shk：限时落库，超时按写失败走既有出口【迁移方案§5-C-2】
        } catch (Exception ex) {
            Raise(AlarmLevel.Critical, AlarmKind.RecoveryInconsistent, v.RmsId, $"车{v.RmsId} 待人工标记落库失败：{ex.Message}");
        }
    }
}
