# B 审查报告：四向车内核（RCS.Domain.Kernel + Infrastructure.Connection/Kernel）

- 审查日期：2026-12-17
- 方式：只读审查，未改代码、未提交
- 范围：`RCS.Domain.Kernel/` 全部（约 2.5 万行）、`RCS.Infrastructure.Connection/Kernel/`（Galaxis 编解码、链路、车型适配）
- 略过：提升机换层（`StartLiftAsync` / `OnLiftDoneAsync` / `RequestLiftEntry` / `ElevatorLiftPort*`、`Layer/LayerAndArbitration.cs` 的换层执行部分），用户明天重做
- 精读：`Vehicles/VehicleExecutor.cs`、`Vehicles/TcpVehicleGateway.cs`、`Runtime/ResourceLedger.cs`、`Runtime/LeaseService.cs`、`Runtime/PermitService.cs`、`Runtime/SiteRuntime.Loop.cs`、`Runtime/RecoveryService.cs`、`Services/PersistentDeviceTaskStore.cs`、`Services/KernelSessionFactory.cs`、Galaxis 适配
- 子代理协助审查：`Strategies/`（DispatchCoordinator 等）、`Legacy/BusinessBridge.cs`、`Legacy/ProjectionWriter.cs`、`Services/PersistentJobStore.cs`；结论经抽查后并入第 3 节

## 0. 总体评价

内核主体（单写者消息循环、段许可判据链、先库后发、停稳证据、写权令牌围栏、重启重建“宁可多占”）设计严谨，注释到位，没发现锁格/解锁明显不对称、会直接导致格子泄漏的硬伤。问题主要集中在两类：

1. **执行器（VehicleExecutor）层的边角路径**：任务号保证在“重复回执”“人工自恢复”“重启时库里有多条活动任务”这三处有漏洞；落库失败/对账失败之后留下的“孤儿活动任务”不会被清理。
2. **可维护性**：`VehicleExecutor`（1110 行、40 多个可变字段）和 `DispatchCoordinator`（1380 行）职责过多；部分协议细节（1 字节任务号、Duplicate 语义、急停能力）散在通用执行器里；有几处热路径是线性扫描。

严重度说明：**高** = 可能让车动错或让作业/车永久卡死且没有告警；**中** = 卡住但有告警需要人工，或数据长期不一致；**低** = 日志、性能、可维护性或极端条件下才会出现。“待确认”表示依赖协议或现场行为，需要验证。

---

## 1. 重点：四向车任务号 1~255 保证的漏洞

现有保证：①每车同时只有一条在途指令（`_task` 不为空时不发新任务）；②发号时跳过车当前上报的号（`AllocateNextWireTaskNo`，`VehicleExecutor.cs:665-673`）；③重启时 `Adopt` 用库里活动任务的号恢复 `_lastTaskNo`（`VehicleExecutor.cs:267-270`）。以下是发现的漏洞：

### 1.1【中，待确认】回执“重复（Duplicate）”被当成“已收到”，新任务可能实际没执行
- 位置：`VehicleExecutor.cs:397-400`；Galaxis 映射 `GalaxisVehicleCodec.cs:39-45`（taskResult 2 → Duplicate）
- 现象：车回 Duplicate，说明车认为“这个号我已经有了”，**本次新下发的内容被车丢弃**。执行器把它当 Received，任务标成 Accepted，然后等完成。
- 触发场景：只有当车记得的“已有任务号”不止当前上报的那一个时才会出现。例如车内部保存了最近几条任务号，或者重启后 `_lastTaskNo` 从 1 开始（见 1.3），新号与车近期用过的号相同但不是当前上报号，跳号逻辑挡不住。
- 后果：新任务没执行，车停着。要等 `NoProgressMs`（默认 60 秒）才报 NoProgress 故障；**如果现场把 `NoProgressMs` 配成 0，车会永久停在 Accepted，没有任何故障**。
- 建议：Duplicate 只在“本任务已经重发过（`_resend > 0`）”时才算收到；首次发送就收到 Duplicate，按“号冲突”处理：任务标 Unknown + 报故障，或者换下一个号重发（需协议确认车回 Duplicate 后不会执行）。同时要和厂家确认 Galaxis 的 Duplicate 判定是“等于最近一个号”还是“在近 N 个号里”。

### 1.2【中】人工自恢复（SelfRecover）不检查在途任务，之后的超时重发可能让车执行旧指令
- 位置：`VehicleExecutor.cs:1019-1028`（无门控）、`VehicleExecutor.cs:445-452`（回执超时同号重发）；人工入口 `CommandHandlers/KernelManualCommandHandler.cs:143-147` 只校验回退距离，不看车的状态（对比同文件 `:200-224` 的原地取放货：要求无作业认领、车空闲）
- 触发场景：任务 N 处于 Sent（车没回执，例如链路抖动），`_stopping == null`；这时人工调用自恢复 → 分配 M = N+1 并下发；车执行完自恢复后当前号变成 M。下一次定时器发现任务 N 超时，**把 N 的原帧重发**；对车来说 N 已不是当前号，会被当成新任务执行，车按旧路线段行驶。
- 后果：人工处置之后车出现意外运动，属于安全问题（概率低，但后果重）。
- 建议：`SendSelfRecoverAsync` 在 `_task != null`、`_stopping != null`、`RouteActive`、`_recovered != null` 时拒绝并返回原因（和 `StartServiceAsync` 同一套前置条件）；另外，下发任何“非任务”帧（急停/自恢复）之后，把当前 `_task` 的重发计时冻结或标 Unknown。

### 1.3【中】重启时同一台车库里有多条活动任务，只有最后一条被对账，其余永久残留；`_lastTaskNo` 可能被恢复成旧号
- 位置：`TcpVehicleGateway.cs:203-210`（逐条 `Adopt`，后一条覆盖前一条）、`VehicleExecutor.cs:267-270`、`DeviceTaskRepository.GetActiveAsync`（按 task_id 升序返回全部 active 行）
- 同车出现多条 active 行的来源（都已在代码里确认）：
  - a) **对账失败**：`ReconcileRecoveredAsync` 超时分支把任务标 Unknown 后 `_recovered = null`，但没把它挂到 `_task`（`VehicleExecutor.cs:1010-1012`）。执行器内存里已没有这条任务，之后人工登记、发新任务都不会再处理它，库里这行 Unknown（active=1）一直存在。
  - b) **落库结果不明后换段**：`TrySaveNewAsync` 失败时记 `_retryNew`（`:703`），只有同一路线、同起止步、同种类时才复用原 TaskId（`:642`）。等待重试期间许可往前推了，`to` 变了，就会生成新 TaskId，旧的那行如果其实已提交，就成了永远 Sent 的孤儿。
- 后果：每次重启都会“取回”这些孤儿（日志里的取回条数偏大）；只有 task_id 最大的那条被对账，其余永不收尾；如果被对账的是旧孤儿，`_lastTaskNo` 被恢复成旧号，新号可能和车近期用过的号相同（再叠加 1.1 就会被吞）。
- 建议：
  1. `RecoverAsync` 按车分组：只把 task_id 最大的一条交给 `Adopt`，其余直接写 Cancelled（或 Unknown→Cancelled 并记审计）。
  2. `ReconcileRecoveredAsync` 的 Unknown 分支应把任务转成 `_task`（保持“有未决任务”门控，人工作废时按停稳证据收尾），不要直接丢掉。
  3. `_retryNew` 在 `to` 改变时，先把旧 TaskId 写成 Cancelled 再换新号。
  4. 把“每车最近一次使用的线上任务号”单独落库（或从全部历史行取最大 task_id 那条的 WireTaskNo），重启时无论有没有活动任务都恢复 `_lastTaskNo`，不再从 1 开始。

### 1.4【低】已结束的同号路线再次下发会被重新执行
- 位置：`VehicleExecutor.cs:159`：只在 `_route.RouteId == route.RouteId && !_done` 时视为重复。
- 场景：路线已经 Completed/Failed（`_done = true`），内核又按同一路线号重发（`RouteDispatcher` 的下发结果未知同号重发，`RouteDispatcher.cs:419`）。如果车还停在第 0 步所在格，执行器会把它当新路线从头执行一遍。目前 `TcpVehicleGateway` 只有“车未登记/网关已关”才抛异常，同号重发基本到不了执行器，所以算潜在问题。
- 建议：执行器记住最近若干条已结束的路线号和终态，收到同号路线时直接补报终态，不要重新执行。

### 1.5【低】许可返回 RouteExpired 时执行器无限重问
- 位置：`VehicleExecutor.cs:561-593`；内核侧 `PermitService.cs:63-64` 对路线号不符返回 `Hold(RouteExpired)`
- 场景：内核已结束/替换了路线，但执行器还没收到取消或新路线（推送丢失、内核侧收尾没有通知适配层等）。执行器每隔 `PermitRetryMs`（默认 2 秒）问一次，永远是 Hold，车停在任务边界，路线一直显示进行中。
- 建议：收到 `Hold` 且 `Reason == RouteExpired` 时，执行器在任务边界直接报 `Cancelled(_exec)` 并结束本路线。

### 1.6 已核对、没有问题的点
- 回绕：`GalaxisCodec.NextTaskNo`（1..255 循环，0 → 1）与跳号逻辑配合，在“每车只有一条在途 + TCP 有序”的前提下，单靠当前上报号就能避免旧完成帧误判。
- 急停/自恢复不落设备任务：急停只在 `CanEStop` 时发（Galaxis 不支持急停）；`StopEvidence` 在 `CanEStop` 时不比任务号，不会误判。
- 离线重发：离线期间顺延计时、不计次数（`:446`），重新上线后次数清零（`:309`）。
- 人工登记作废的请求号：内核同一时刻只允许一条待确认登记（`VehicleLifecycle.cs:257-259`），执行器覆盖 `_invalidateRequestId` 不会丢确认。

---

## 2. 其他 bug 与缺陷（内核运行时 / 执行器 / 网关）

| # | 严重度 | 位置 | 问题 | 触发场景与后果 | 建议 |
|---|---|---|---|---|---|
| 2.1 | 中 | `TcpVehicleGateway.cs:141-142` | 执行器抛异常时只记日志，不通知内核 | 执行器任何未预料的异常（如 `SendNextTaskAsync` 的 `InvalidOperationException`、索引越界）都会被吞掉，执行器状态可能停在一半（例如 `_pending` 已清但新路线没切上）。内核收不到故障，车“看起来正常”但不动；同一个异常每个 tick 都可能再抛一次，刷日志 | 捕获后调用 `RaiseFaulted(new VehicleFaulted(rms, "ExecutorError", ...))`，同一种异常限流告警；让内核把车冻结、交人工 |
| 2.2 | 中（待确认） | `ResourceLedger.cs:127-130` + `LeaseService.cs:54` | 巷道方向锁只按“是否持有”判断，不比方向 | 车已持有巷道 L 的 Positive 锁，在巷道内重规划或掉头（Turn180）后改走 Negative，不会重新申请方向；另一台车仍可按 Positive 同向进入，两车在巷道里对向相遇。格级占用能防止相撞，但会退化成对顶，只能靠死锁检测或人工处理 | `Holds` 改成按方向判断：持有方向不覆盖本次方向时，申请“升级”为 Both（或先释放再按新方向申请，走 `Check`）。需确认现场路线会不会在巷道内反向 |
| 2.3 | 中 | `VehicleExecutor.cs:941-946`、`:454-456`、`:462-466` | 结果不明（Unknown）的任务一直挂在 `_task` 上，此后收到的新路线永远停在 `_pending` | 停稳证据超时、重发用尽、无进展三条路径都会保留 Unknown 任务（设计如此，交人工）。但期间内核如果下发新路线，执行器先回 Accepted，然后 `TrySwitchPending` 因 `_task != null` 一直不切换，也不回 Rejected，内核侧该路线卡在“已接收” | `_task.Status == Unknown` 时，`OnRouteAsync` 直接回 `Rejected("车有结果不明的任务，需人工登记")` |
| 2.4 | 低（待确认） | `SiteRuntime.Loop.cs:188-191` | 循环上、`_depth == 0` 时重入的事件用 `_ = DrainInboxAsync()` 后台启动 | 发生在消息收尾阶段（`SweepRequestsAsync` 期间）有同步回调事件时：DrainInbox 在第一个 await 后与收尾流程并发执行，甚至延续到下一条消息，打破单写者。目前生产网关全部走邮箱、不会同步回调，所以暂时触发不了 | 改成只入队，由 `FinishOperationAsync` 末尾统一再 drain 一次（循环到 inbox 为空），不要 fire-and-forget |
| 2.5 | 低 | `ResourceLedger.cs:257-260`、`:268-279` | 重启 `Restore` 复用 `Add` 的合法性校验，任何一条库里的非法租约（如同一提升机两条 Held）都会直接抛异常，整个重建失败、内核 fail-closed | 历史数据有脏行时，内核起不来，而且报错不直观 | `Restore` 遇到非法组合时：保守保留（宁可多占）+ Critical 告警 + 记录，不要抛；或者在重建前单独做一次数据体检并给出可读报告 |
| 2.6 | 低 | `PersistentDeviceTaskStore.cs:166-190` | `FromRow` 里 `Parse<DeviceTaskKind>` / `Parse<DeviceTaskStatus>` 遇到未知字符串会抛异常 | 枚举改名或有手工改库时，`RecoverAsync` 失败，整个会话起不来 | 解析失败的行单独告警并跳过（或当成 Unknown 处理） |
| 2.7 | 低 | `VehicleExecutor.cs:622-627` | 单段格数上限切段时，找不到合法停点就停在 `_exec + 1`，这一格可能是禁停格；另外“格数”实际按步数计（原地转向步也算一步） | `MaxSegmentCells` 设得较小、且路口连续禁停格较长时，会把车段尾放在路口里 | 找不到合法停点时不切（发完整段），或者向后找第一个合法停点；按“换格步数”计数 |
| 2.8 | 低（待确认） | `GalaxisVehicleCodec.cs:39-45` | taskResult 不认识的值（3、255 等）一律映射为 Error | 协议如果新增“执行中”之类的中间状态，执行器会把正常任务当失败、走 BeginStop(Fail) | 未知值映射成 Unknown：只记日志，不当失败；与协议表逐值核对 |
| 2.9 | 低 | `VehicleExecutor.cs:117`、`:642` | `_retryNew` 切换路线后不清空 | 只影响内存，不会误用（有路线号比较）；和 1.3 的第 3 点一起处理 | 切换路线、路线结束时清空 |
| 2.10 | 低 | `TcpVehicleGateway.cs:133-136` | `PostWhenDone` 投递失败时（网关已关）静默丢弃 work | 只在关闭时发生：`_asking`/`_liftAsking` 永远为 true，影响不大，但关闭期间等待者靠超时才结束 | 投递失败时记一次日志即可 |

说明：`ResourceLedger`/`LeaseService` 的获取—释放是对称的：获取只在 `CommitGrantAsync` 一处（失败按 `acq.Acquired` 精确回退，`PermitService.cs:345-371`），释放只走 `ReconcileLeases` 一个规则入口，加上每拍兜底和重启全扫。没有发现格子或租约泄漏的路径。段许可“试算与申请不一致”有 Critical 兜底。

---

## 3. 调度策略层（Strategies / Legacy / PersistentJobStore）

（子代理审查结果，经抽查后合并，见下）

<!-- STRATEGIES_PLACEHOLDER -->

---

## 4. 优化、简化与解耦

### 4.1 低风险，可立即做

| # | 位置 | 做法 | 收益 | 风险 |
|---|---|---|---|---|
| O1 | `ResourceLedger.cs:137-141` | `IsQuarantined(int cell)` / `QuarantinedCells()` 每次扫描全部租约；增加 `HashSet<int> _quarantinedCells`，在 `Add`/`Remove` 时维护 | `CheckStep` 每一步都会调用，许可评估从 O(步数×租约数) 降到 O(步数) | 低：只在唯一写入点维护 |
| O2 | `VehicleExecutor.cs:816-823`、`:880-892` | `LiftOfCell` / `LiftIdOf` 每帧都遍历全部设施的全部格；构造时预先算出 `Dictionary<int,int> cell→liftId` | 每帧状态处理少一次 O(设施×格) 遍历 | 低（2026-12-23 已做：`SiteMap.LiftOfCells`） |
| O3 | `VehicleExecutor.cs:131` | `_stopping` 用字符串 "Cancel"/"Fail"/"Invalidate" 表示状态，改成枚举 `StopKind` | 避免拼写错误，`switch` 能做穷举检查 | 极低 |
| O4 | 多处魔法数字 | `AdvanceAsync` 的 `guard < 32`（`:496`）、`_staleWarned.Count < 64`（`:392`）、空闲上报间隔 1 秒（`:365`）、网关积压告警间隔 10 秒（`TcpVehicleGateway.cs:108`）、关闭排空 5 秒（`:320`）、`_taskId` 种子 ×1000（`:53`），收进 `VehicleGatewayOptions` 或命名常量 | 现场调参不用改代码，语义清楚 | 极低 |
| O5 | `TcpVehicleGateway.cs:226-232` | `DrainAsync` 用 `Task.Delay(1)` 轮询 `_pending`；改成计数归零时完成一个 `TaskCompletionSource` | 测试和关闭时 CPU 空转少，返回更及时 | 低 |
| O6 | `VehicleExecutor.cs:224-257` 与 `:676-696` | 原地服务和路线段的“编码→落库→记号→发帧”是两份相似代码，抽成同一个 `EncodeSaveSendAsync(task, cmd, onSaved)` | 少一份重复；任务号/重发计数的维护只留一处，降低 1.x 类问题再出现的概率 | 低 |
| O7 | `PermitService.cs:81-86`、`LeaseService.cs:86` | 每次评估都为所有车重新算 `OccupiedCells()`，`ZoneBlocker` 每个区域都新建一个 `List`；改成每条消息算一次、缓存，再复用缓冲 | 车多时减少内存分配和 GC | 低：单写者内，消息内状态不变 |
| O8 | `GalaxisVehicleCodec.Decode` 与 `Normalize` | 生产上行（旧驱动解码 → `Normalize`）和验收上行（`Decode(byte[])`）是两条路径；加一组“同一帧走两条路径结果相同”的回归测试 | 防止两条路径悄悄分叉，验收通过但现场不对 | 无（只加测试） |
| O9 | `TcpVehicleGateway.cs:203-210` | 1.3 的“按车分组只采纳最新、其余收尾”可以单独作为一个小改动 | 数据卫生，重启日志准确 | 低 |

### 4.2 需要较大重构

| # | 对象 | 做法 | 收益 | 风险 |
|---|---|---|---|---|
| R1 | `VehicleExecutor`（1110 行，40 多个可变字段） | 按职责拆成几个只在邮箱里调用的组件：① `WireTaskNoAllocator`（纯函数：上次号 + 车当前号 + 协议规则 → 新号，可单测回绕和跳号）；② `SettleTracker`（停稳 / 空闲 / 停车证据，输入帧输出判定，纯逻辑）；③ `DeviceTaskJournal`（T7：先库后发、`_unsaved` 补写、`_retryNew`、写权围栏）；④ `PermitAsker`（问询节流、推送合并、RouteExpired 处理）；⑤ `StopProcedure`（取消/失败/作废状态机）；⑥ `LiftRide`（重做时直接独立出来）。`VehicleExecutor` 只负责编排 | 每块都能单独测试；任务号、停稳这些关键规则不再和发帧、落库混在一起；提升机重做时不用碰其他逻辑 | 中：状态字段之间有隐式关联（如 `_task`/`_service`/`_recovered` 三者互斥），拆分前要先补一套基于 `IExecutorHost` 假实现的回放测试，覆盖现有场景 |
| R2 | 协议语义从通用执行器里移出 | 1 字节任务号与“跳过当前号”、Duplicate 的含义、急停能力、逻辑坐标兜底停稳，目前写死在 `VehicleExecutor` 里（注释也写着 Galaxis）。在 `IVehicleCodec`/`IVehicleAdapter` 上增加 `ITaskNoPolicy`（分配、冲突判定、Duplicate 怎么算）和能力声明 | 以后接别的车型（AGV 等）不用改执行器；Galaxis 的特殊处理集中在一处，便于和厂家核对 | 中：接口改动要同时改验收模拟车 |
| R3 | `TcpVehicleGateway` 命名与位置 | 类本身和 TCP 无关（链路在 `IVehicleLink` 里），实际是“设备执行网关 + 每车邮箱调度器”。可以改名为 `VehicleExecutionGateway`，把邮箱（Mailbox/RunAsync/TickAll/DrainAsync）抽成通用的 `PerKeyActorScheduler<T>` | 邮箱调度可以复用（提升机、输送机执行器也需要同样的模型），网关只剩端口翻译 | 低到中：主要是改名和移动代码，DI 注册要跟着改 |
| R4 | 设备任务落库热路径 | `PersistentDeviceTaskStore.SaveAsync` 每次状态变化都要：开事务 + 围栏检查 + `GetForUpdate` + 序列化 JSON + `NextWireCommandSeq`（首写），而且是在车邮箱里同步等。可以改成“新任务（Sent）同步写，Accepted/Completed 走带版本的异步合并写（只保留每个 TaskId 的最新状态）”，重启时靠执行器对账兜底 | 车多、库慢时邮箱不容易积压（积压会推迟停稳判断和回执处理） | 中：要重新论证“先库后发”只需要约束 Sent 这一步；终态异步写丢失由重启对账补，和 T7 现有设计一致 |
| R5 | 内核 ↔ Galaxis 适配边界 | `GalaxisVehicleCodec.EncodeAsync` 依赖原程序的 `IDriver.EncodeOutput` 组帧，上行又依赖 `AutoReceiveTcpCommandHandler` 调旧驱动解码；内核链路的可用性受旧程序驱动生命周期影响。建议把 `GalaxisCodec`（纯编解码）作为唯一真源，旧驱动反过来调用它，内核不再经过旧驱动 | 两条编解码路径合成一条，O8 的分叉风险消失；内核可以脱离旧程序单独做验收 | 中到高：涉及旧程序收发链路，要和 A 组（设备驱动）的审查结论一起排期 |

---

## 5. 前 10 条优先改动清单

| 优先级 | 改动 | 对应条目 | 估计工作量 |
|---|---|---|---|
| 1 | `SendSelfRecoverAsync` 增加前置条件（有在途/未决任务、停车流程中、有路线时拒绝），防止人工自恢复之后旧任务被重发执行 | 1.2 | 小 |
| 2 | Duplicate 回执只在重发过之后才算“已收到”；首次发送就回 Duplicate 按号冲突处理（标 Unknown + 故障，或换号）；同时与厂家确认 Duplicate 语义 | 1.1 | 小 + 协议确认 |
| 3 | 执行器异常转成设备故障上报内核（`ExecutorError`），并对同类异常限流告警 | 2.1 | 小 |
| 4 | 重启对账：按车只采纳最新一条活动任务，其余收尾；`ReconcileRecoveredAsync` 的 Unknown 分支把任务转为 `_task` 而不是丢掉 | 1.3 a | 小到中 |
| 5 | 落库每车“最近线上任务号”，重启时总能恢复 `_lastTaskNo`；`_retryNew` 换段时先把旧 TaskId 写 Cancelled | 1.3 b、2.9 | 中 |
| 6 | 有 Unknown 任务时，新路线直接回 Rejected，不进 `_pending` 静默等待 | 2.3 | 小 |
| 7 | 许可 `Hold(RouteExpired)` 时执行器在任务边界结束路线（报 Cancelled），不再无限重问 | 1.5 | 小 |
| 8 | 巷道方向锁按方向判断“是否已持有”，反向时升级或重新申请；先确认现场是否会在巷道内反向 | 2.2 | 中 |
| 9 | 低风险性能/可读性改动一并做：隔离格索引（O1）、提升机格索引（O2）、`_stopping` 枚举化（O3）、魔法数字配置化（O4） | O1–O4 | 小 |
| 10 | 拆分 `VehicleExecutor` 第一步：先抽出纯函数 `WireTaskNoAllocator` 与 `SettleTracker`，补齐任务号回绕、跳号、重启恢复、Duplicate 的单元测试，再决定后续拆分 | R1、R2 | 中 |

（第 3 节调度策略层如果有高危项，按严重度插入上表，见第 3 节末尾的“合并说明”。）
