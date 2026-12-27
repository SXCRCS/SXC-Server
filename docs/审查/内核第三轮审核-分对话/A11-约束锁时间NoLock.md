# A11 约束、锁、时间、NoLock

- 审查范围：所有 `Lock(` 用法、仓储/查询里的 `NOLOCK`、`Deadlock.Assert`、`UnitOfWork`、`MssqlDapperContext` 参数类型、UTC/本地时间列、唯一索引/约束、`KernelEntityUtc`/`AsUtc`、日期时间默认值、`CommandTimeout`、`Lock.Ulock/UHoldLock/Slock`。涉及内核仓储、内核用到的业务桥接/投影/归档/清理/人工入口与 Hangfire 作业。
- 实际看过的主要文件 / diff：
  - 数据库访问层：`RCS.Infrastructure.Database/Seedwork/Lock.cs`、`MssqlDapperSchema.cs`、`MssqlDapperContext.cs`、`Deadlock.cs`、`Parameters.cs`；`RCS.Infrastructure.Repository/UnitOfWork.cs`；`RCS.Domain.Seedwork/CommandBus.cs`；`RCS.Infrastructure.Database/Repository/AbstractDatabase.cs`。
  - 内核仓储：`KernelRuntimeRepository.cs`、`KernelJobRepository.cs`、`KernelAuditRepository.cs`、`KernelProjectionRepository.cs`、`KernelEntityUtc.cs`、`DeviceTaskRepository.cs`、`BusinessTaskRepository.cs`、`CellCommonRepository.cs`、`RMSTaskHisRepository.cs`、`InstructionRepository.cs`、`SiteMapRepository.cs`。
  - 内核服务/网关：`PersistentKernelStore.cs`、`PersistentJobStore.cs`、`PersistentDeviceTaskStore.cs`、`PersistentKernelAuditSink.cs`、`PersistentProjectionSink.cs`、`PersistentUserOpLog.cs`、`KernelSession.cs`、`KernelSessionFactory.cs`、`Legacy/BusinessBridge.cs`、`Legacy/ProjectionWriter.cs`、`Runtime/HostOutbox.cs`、`Runtime/KernelJournal.cs`、`Runtime/StoreQueue.cs`、`Runtime/RequestTracker.cs`、`Vehicles/VehicleExecutor.cs`。
  - 命令/清理/归档：`CommandHandlers/DeleteKernelRecordCommandHandler.cs`、`ArchiveKernelRecordCommandHandler.cs`、`ArchiveDeviceTaskCommandHandler.cs`、`CommandHandlers/KernelManualCommandHandler.cs`、`RCS.Presentation.Rest/Jobs/{KernelHistoryCleanupJob,DeviceTaskArchiveJob}.cs`、`RCS.Application.Command/Implements/KernelService.cs`。
  - 结构：`docs/审查/内核第三轮审核-分对话/_实际库结构-20261226.md`、`_主审自审-数据库死锁线索.md`、`内核两份评审-核实结论.md`、相关 `KERNEL_INDEXES@001~004.sql`；`git diff` 看了上述内核相关改动。
- 本轮库级只读事实（主审提供）：`is_read_committed_snapshot_on = False`、`snapshot_isolation_state = OFF`、`compatibility_level = 130`；`Database:Default` 与 `Database:Wms` 当前同一库。读会与写互等，下文按此判断。
- 结论摘要：**高 0 / 中 2 / 低 5**。最重的是两条：① 启动加载对 `claim_fence` 用 `Slock`（=HOLDLOCK）持到事务结束，而归档在同一事务里先删 `move_request` 再删 `claim_fence`，加载随后还要读 `move_request`，可能形成“加载等归档的 move_request、归档等加载的 claim_fence”的死锁环；② 审计/告警写库不核对本会话写权令牌，旧会话排空时用新令牌算幂等号，`UQ_kernel_audit_op_kind` 会把同 kind 同序号的新会话审计当成重复而静默丢弃。其余为缺 `NoLock`、清理边界、死锁判定码、约束名实不符、超时口径不一致。锁/约束/时间三张清单见下。

## 一、锁清单（`Lock` 实际语义与持锁范围）

`MssqlDapperSchema.cs:519-530` 的映射：`Slock → HOLDLOCK`（不是普通共享锁，S 锁持到事务结束并带范围锁）、`Ulock → UPDLOCK, ROWLOCK`、`UHoldLock → UPDLOCK, HOLDLOCK`、`NoLock → NOLOCK`、`Xlock → XLOCK`。`AbstractDatabase.cs:40-59` 在首次访问时自动 `BeginTransaction`，`Save()` 才提交，`Flush()`/`Dispose()` 才回滚；因此下文的“事务”均指整个工作单元。

| 位置 | 提示 | 持锁与评估 |
|---|---|---|
| `KernelRuntimeRepository.cs:29-36`（默认 `Slock`） | `Slock`→`HOLDLOCK` | 每次 `CheckFence`（`PersistentKernelStore.cs:69-77`）在 `site_runtime` 行上取 S 范围锁，持到该写事务提交；各车写事务之间 S 兼容，写权接管须等所有在途写事务结束。这是核实结论“基线15 故意这样”，不再单列为问题；但 `KernelManualCommandHandler.cs:237` 的暂停/恢复是 `UPDATE site_runtime`，也要等这些 S 锁释放（默认 30 秒超时），属于该设计已知代价。 |
| `KernelRuntimeRepository.cs:29-36`（`forUpdate:true`） | `UHoldLock` | `AcquireWriterAsync`（`PersistentKernelStore.cs:84-121`）持 U+HOLDLOCK 直到提交，与在途 S 互斥，符合“接管等写完”。 |
| `KernelRuntimeRepository.cs:340-348`、`:374-413` | `Slock`→`HOLDLOCK` | `GetClaimFencesAsync`、`LoadRawSnapshotAsync` 在恢复期读全场地车辆/路线/意图/租约/fence 时持 S 范围锁到 Load 事务结束。`LoadAsync` 先取 fence、再在 `GetOpenMoveRequestsAsync` 读 `move_request`；归档又在同一事务里先删 `move_request`、后删 `claim_fence`，可形成死锁环，见 A11-1。`LoadRawSnapshot` 读的车辆/路线/租约没有被归档写，未发现与归档的环。 |
| `KernelJobRepository.cs:147-155` | `Ulock`（本轮由 `UHoldLock` 改为 `Ulock`） | 按 PK 读一行；空行不加间隙锁。重复插入依赖作业库单实例串行（`PersistentJobStore._saving`，`PersistentJobStore.cs:199-215`）；旧的 `UHoldLock` 空档保护被去掉，单写者规则下不触发。 |
| `KernelJobRepository.cs:198-242` | `Ulock` | 归档按 `status ∈ {Completed,Cancelled}` 取最早最多 200 张，UPDLOCK 覆盖这些行并持到整个归档事务结束，且无 `READPAST`；会等待同时在途的作业写。归档窗口饿死问题见主审 A05 第 1 条，不重复。 |
| `KernelRuntimeRepository.cs:84-102` | `Ulock` | 接管写权时锁该场地全部 `vehicle_runtime` 行，仅启动/接管；无并发写者，可接受。 |
| `KernelProjectionRepository.cs:105-109`、`:138-142` | `Ulock` | 按 `run_status_rms`/`cell_code` 批量锁 `WCS_CELL`，多行持到投影批量事务结束；普通 SELECT 的 S 锁在语句结束即释放，不形成持到事务结束的转换环（见 A11-7）。 |
| `KernelRuntimeRepository.cs:194-202`、`:301-322`、`:324-338` | `Ulock` | 租约、移动请求、认领 fence 均按 PK/唯一键定位，锁单行；空行不锁间隙，依赖单实例队列（A01 已核对）。 |
| `KernelAuditRepository.cs:36-44` | `UHoldLock` | 按 `UQ_kernel_audit_op_kind` 的键判重，存在则锁该行、不存在则锁空档，防并发重复审计；键与唯一索引一致，判断正确。 |
| `SiteMapRepository.cs:70-78` | `UHoldLock` | 发布地图配置时读最新配置；只在内核启动/发布地图时，读行锁与写入同事务，量小。 |
| `Lock.Slock` 命名本身 | — | 名为 Slock，实际是“共享锁并持到事务结束 + 范围锁”，不是普通读共享锁。全库只在内核运行态/地图等 6 处使用；建议至少改注释或改名，免得后续把只读映射查询当成普通 S 锁使用。 |

**锁评估**：内核侧的 UPDLOCK 目标基本都是主键或唯一索引，未发现“按非索引列做 Ulock 全表扫”的内核写路径。`KernelJobRepository.ArchiveFinishedAsync`、`DeleteOrphanRoutesAsync` 以及投影的 `WCS_CELL` U 锁会锁多行，但都在受控的后台/接管路径；除 A11-1 的 `claim_fence`/`move_request` 环外，本次未发现新的“确定环”。`Deadlock.Assert` 的判定问题见 A11-4。

## 二、约束清单（唯一索引/约束是否真在保护）

索引以 `_实际库结构-20261226.md:1039-1202` 和 `KERNEL_INDEXES@001~004.sql` 为准。

| 约束 | 位置 | 核对结果 |
|---|---|---|
| `UQ_kernel_job_active_rms` `(site,claimed_by) WHERE active=1 AND claimed_by IS NOT NULL` | 快照 `:1046`；`KERNEL_INDEXES@003.sql:3-4` | 真实生效。内核内存侧在同车认领前检查（`JobStateMachine.cs` 的 `Initialize/Claim` 校验 `ClaimedBy` 活动作业），DB 兜底；若被异常触发是 SqlException 2601/2627，不会被 `Deadlock.Assert` 当死锁重试，会以“认领失败”返回。当前单实例路径未发现能触发它的正常步骤。 |
| `UQ_kernel_job_active_service_point` `(site,service_point_key)` | 快照 `:1047`；`KERNEL_INDEXES@003.sql:5-7` | **实际不生效**：全库没有写 `kernel_job.service_point_key` 的代码（`PersistentJobStore.ToRow` 未赋此列，`KernelPersistenceConverter` 也没有对应写入口），列恒为 NULL，筛选条件恒不成立。见 A11-5。 |
| `UQ_device_task_active` `(site,rms_id) WHERE active=1` | 快照 `:757`；`KERNEL_INDEXES@001.sql:67-68` | 生效。执行器用 `_unsaved.Count>0` 阻止下一条新任务（`VehicleExecutor.cs:571`），终态先写完再发新任务；`DeviceTask.IsActive` 覆盖 Sent/Accepted/Unknown。异常触发会被 `SaveNewAsync` 当落库失败重试（`VehicleExecutor.cs:824-852`），当前路径未发现要求“同车两条 active”的正常业务。 |
| `UQ_device_task_route_seq`、`UQ_device_task_wire_command` | 快照 `:758-759`；`KERNEL_INDEXES@001.sql:63-66` | 生效。seq 按路线内 `_taskSeq+1`；路线号来自持久序列、重启不续跑旧路线（A01/D03 已核对）；wire id 来自 `device_task_seq`，新任务才取号。重启后沿用原任务号由 `Adopt/id` 对账，正常不冲突。 |
| `UQ_vehicle_intent_active` `(site,rms_id,intent_kind) WHERE state='Active'` | 快照 `:1176`；`KERNEL_INDEXES@001.sql:24-26` | 生效。只有 `SaveVehicleAsync` 的 `SyncIntent` 写意图（`PersistentKernelStore.cs:177-194`），每车写事务由 `StoreQueue` 串行；`GetActiveIntentAsync` 的 NOLOCK 决策读没有第二写者时不构成并发插入。单写者破坏时才会出现 2601，届时不会按死锁重试。 |
| `UQ_lease_held_owner` `(site,layer,kind,resource,owner_rms) WHERE status=0` | 快照 `:803-804`；`KERNEL_INDEXES@001.sql:35-36` | 只保证“同一持有者对同一资源最多一条 Held”，**不保证同一资源只有一个持有者**；资源独占完全靠内存 `ResourceLedger`（`ResourceLedger.cs:182-201`），DB 不兜底。用户规则“一个库只连一个后端”下可接受，但注意它不能当跨实例防重。 |
| `UQ_lease_cell_quarantine` `(site,layer,resource_id) WHERE kind=0 AND status=1` | 随上 | 只覆盖“格”隔离，设施（提升机/充电位）隔离没有对应的唯一索引；`ResourceLedger.Quarantine` 靠内存幂等。不是当前故障，但 DB 侧未全兜。 |
| `UQ_kernel_audit_op_kind` `(site,operation_id,kind)` | 快照 `:777`；`KERNEL_INDEXES@001.sql:53-54` | 生效；但操作号的生成依赖“当前库令牌 + 本会话序号”，见 A11-2。 |
| `UQ_wcs_user_op_operation` `(site,operation_id)` | 快照 `:1202`；`KERNEL_INDEXES@003.sql:16-17` | 生效但**实际上没有保护到重复**：`KernelManualCommandHandler.cs:60` 每次新 `Guid.NewGuid()`；`PersistentUserOpLog`（`:28-46`）先 `ExistsAsync` 再插入，而 `ExistsAsync` 是不加锁的查询（`KernelUserOpRepository.cs:21-28`）。相同操作号并发重试语义上没有入口，即使发生插入冲突会是 2601 而非幂等返回。 |
| `PK_move_request`；已删除的 `UQ_move_request_claim_segment` | `KERNEL_INDEXES@004.sql:1-4` | 旧唯一索引因 `job_id/claim_version` 可空会误伤人工请求，本轮改为普通索引；请求号由 `JobRules.RequestIdOf(site,job,segment,claim)` 决定（`JobStateMachine.cs:34`），PK 已能防同号重复，未见“删了唯一后重插同请求”的路径。 |
| `outbox_msg` 无 `(site,seq)` 唯一、`rms_tasks.Task_no` 无唯一 | 快照 `:814-816`、`:837-843` | 均为既有设计/前轮已讨论；本对话不重复，只提示：后者在本轮 `RowAsync`/`DeleteRmsTask` 改为按 `Task_id` 更新/删除时不能保证“Task_no 只一行”，代码已按“可能多行”处理（`RMSTaskRepository.cs:514-518`）。 |

## 三、时间与 NoLock 清单

**时间列/写入口径**
- 内核表 `*_utc`：`kernel_job/device_task/lease/route/vehicle_intent/vehicle_runtime/site_runtime` 的读回统一由 `KernelEntityUtc.AsUtc`（`KernelEntityUtc.cs`）补 Kind；写入均用 `DateTime.UtcNow` 或注入时钟。`ToRow`/转换器里的 `created_at_utc/updated_at_utc` 均 UTC。
- 未补 `AsUtc` 的内核表：`move_request`（`GetOpenMoveRequestsAsync`）、`vehicle_charge`（`GetChargeEndsAsync`）、`kernel_audit/outbox_msg` 等。核对结果：`move_request` 恢复用 `payload_json` 重建（`FromMoveRequestRow`，`KernelPersistenceConverter.cs:522-527`）；`vehicle_charge` 只用于排序/计数（`PersistentJobStore.cs:89-94`）；审计/出箱读不做时间运算。未发现因此算错时间的位置，但以后若拿这些列做比较需补 Kind 或 `AsUtc`。
- 旧表（`rms_tasks*`、`T_DEVICE_TASK`、`WCS_CELL`、`IO_CONTROL`、`rms_vehicles`）写入用 `DateTime.Now`/本地时间（`BusinessTaskRepository.cs:38/41/57/202`、`InstructionRepository.cs:123/200/216/240`、`KernelProjectionRepository.cs:54/94`），与旧程序口径一致；`BusinessBridge.NewJob` 把 `rms_tasks.create_time` 按主机本地时间转 UTC（`BusinessBridge.cs:479-481`），`RMSTaskHisRepository.cs:43` 把 UTC 转回本地写 `rms_tasks_his.start_time`，目前成对。
- `evasion_stat.stat_date` 是本地日期：`EvasionAdvisor.cs:33` 用 `now.ToLocalTime().Date`；`vehicle_charge` 等内核记录用 UTC。若主机时区与 `RCS_TASK_TIME_ZONE`（`appsettings.json:5`，Asia/Singapore）不一致，避让统计的“天”和作业 `OrderTimeUtc` 会偏移。见待确认 3。
- 清理：`DeleteKernelRecordCommandHandler.cs:38-40` 用 `DateTime.UtcNow.Date.AddDays(-HistoryKeepDays)` 作为截止，按整天取整，比“超过 N 天”多删最多近 24 小时，见 A11-3。
- `site_runtime.writer_heartbeat_utc`/`updated_at_utc` 只在取得写权时写一次（`PersistentKernelStore.cs:94/103`），暂停/恢复、长期运行都不刷新，`KernelQueryService.GetSiteRuntime` 仍把它暴露给前端（`KernelQueryService.cs:30`）。当前没有代码拿它判断写者是否存活，故不列为问题；若前端或监控当“心跳/最近更新时间”用会误判，建议确认。`site_runtime.version` 在暂停/恢复更新时也没递增（`KernelRuntimeRepository.UpdatePausedAsync`），同样属于写者的字段维护问题，交 A16 复核。
- Hangfire：`KernelHistoryCleanupJob` cron `0 0 18 * * ?` 按 Hangfire 默认 UTC，即新加坡次日 02:00，`appsettings.json:272-273` 的注释口径一致；`[DisallowConcurrentExecution]`。下一次实际执行时间未在 Dashboard 核对（见待确认 4）。

**NoLock 核对（按 RCSI 关闭理解）**
- 只读页：`KernelQueryService`、`KernelDeviceTaskQuery`、`FlowHistoryRepository`、`HistoryQuery`、`DeviceService` 等均已 `NoLock`；未见“决策依据用了脏读”的内核路径。
- 恢复/启动的决策读故意没有 `NoLock`：`GetActiveJobsAsync`（`KernelJobRepository.cs:27-34`）、`GetOpenMoveRequestsAsync`（`KernelRuntimeRepository.cs:350-367`）、`GetByVehicleAsync/GetActiveAsync`（`DeviceTaskRepository.cs:77-95`）、`GetClaimFences/LoadRawSnapshot`（`Slock`）。这些用于“库里到底有什么”，加 `NOLOCK` 会读到未提交状态，判断为正确，不建议改；代价是启动会等待同时运行的老归档/旧写者。
- 更新前按 PK 的条件写已把业务条件放在 UPDATE 中：`BusinessTaskRepository.RowAsync` 的 `NOLOCK` 读 + `Task_id`/`status` 条件（`:51-95`、`:186-203`）；`TryBindJobAsync` 有 `job_id IS NULL`、`TryMarkStartedAsync` 有 `start_time IS NULL`、`UpdateProgressIfChangedAsync` 有 `status<600` 条件，未发现只靠 NOLOCK 结果直接覆盖的情况。
- 仍缺 `NoLock` 的写事务内只读：`CellCommonRepository.GetCellFromZXY`（`:93-98`，桥接取放货前读 `WCS_CELL` 再更新）、`KernelProjectionRepository.cs:41-44` 与 `:58-61`（投影写事务内先读 `WCS_CELL`/`rms_vehicles`）；见 A11-7。`BusinessTaskRepository.ScanTasksAsync` 无 `NoLock` 已知（主审 A06 第 4 条、D03-1），不重复。
- 归档/清理：`DeleteHistoryAsync` 先用 `NoLock` 选主键（`KernelRuntimeRepository.cs:265-298`）再按 PK 删，方向正确；`ArchiveAuditAsync/ArchiveOutboxAsync/ArchiveFinishedAsync` 是写事务内的精确读取，未加 `NOLOCK`，见主审 A05/D01 的锁影响，不重复。
- `KernelAuditRepository.GetFencingTokenAsync`（`:26-33`）读 `site_runtime` 没加锁也没校验；被 A11-2 使用。
- `PersistentKernelStore.CheckFence`/`LoadRawSnapshot` 的 `Slock` 是 `HOLDLOCK`，见锁清单与 A11-1/主审笔记。

**已核对、不单列问题**
- `UnitOfWork.Exit`（`UnitOfWork.cs:45-54`）仍按 `databaseCollection` 逐个 `Save()` 提交；内核 store/job/device_task/audit 均只用了默认库一个连接，跨库提交失败问题见 A06。当前 `Default`/`Wms` 同库不改变工作单元的事务边界（同一 Command 内若有两条连接仍然两次提交）。
- `CommandBus` 死锁重试（`CommandBus.cs:65-101`）：`PersistentKernelStore.Tx`、`PersistentJobStore.WriteAsync` 都传 `replayable:true`，提交失败不重试（`:131-146`）；`ArchiveKernelRecordCommand` 不是 `WorkUnitCommand`，即使没标 Replayable 也会按旧规则重试一次。A11-1 的归档侧因此也被重试。没有发现“非幂等命令被重试”的新例子（D02 的全局审视仍应覆盖）。
- `MssqlDapperContext.NormalizeParam`（`:80-124`）：单值纯 ASCII 字符串按 `DbType.AnsiString`，字符串列表逐项 `DbString(IsAnsi=true)`，日期按 `DateTime2`；`DynamicParameters` 原样透传。未发现正确性缺陷；真库执行计划未看（待确认 6），此项不在 A11 重复报。
- `Deadlock.Assert` 的 `InnerException` 递归和 `UnitOfWork.Catch` 的用法与 `CommandBus` 重试配合正常；只有错误号集合的判断问题（A11-4）。
- 局部逻辑 `Deadlock.Assert` 之外的 `Lock` 目标索引、`UnitOfWork` 提交顺序与 `AbstractDatabase` 自动事务边界没有发现新的“约束/时间/NoLock”问题；其余纯锁顺序留给 D01。

## 问题

### A11-1【中】启动加载的 `Slock`（HOLDLOCK）与归档删除顺序成环：加载等归档的 `move_request`，归档等加载的 `claim_fence`（可能与主审 D01/A05 笔记重复：Slock/归档锁影响）

- 位置：
  - `RCS.Infrastructure.Repository/KernelRuntimeRepository.cs:340-348`（`GetClaimFencesAsync`：`Lock(Lock.Slock)` 读场地全部 `claim_fence`，S HOLDLOCK 持到 Load 事务提交）；
  - `RCS.Domain.Kernel/Services/PersistentKernelStore.cs:224-244`（`LoadAsync` 先 `LoadRawSnapshot`、再 `GetClaimFencesAsync`、最后 `GetOpenMoveRequestsAsync`）；`KernelRuntimeRepository.cs:350-367`（`GetOpenMoveRequestsAsync` 读 `move_request` 时没有 `NoLock`）；
  - `RCS.Infrastructure.Repository/KernelJobRepository.cs:218-238`（归档同一事务内：先删 `move_request`（:232），再删 `claim_fence`（:237））；
  - `Lock.Slock` 的映射见 `RCS.Infrastructure.Database/Seedwork/MssqlDapperSchema.cs:519-530`（Slock→`HOLDLOCK`）。
- 触发步骤：
  1) 内核重启/接管后的启动加载 `PersistentKernelStore.LoadAsync` 开事务，`LoadRawSnapshot` 之后执行 `GetClaimFencesAsync`，在 `claim_fence` 所有行上种下 S HOLDLOCK，并保持到该 Load 事务结束；
  2) 同时 Hangfire `DeviceTaskArchiveJob`（每分钟，`DeviceTaskArchiveJob.cs`/`ArchiveKernelRecordCommandHandler.cs:27-34`）进入 `ArchiveFinishedAsync`：它先在事务里 `DELETE move_request`（对相关行持有 X），然后还要 `DELETE claim_fence`（需要 X，被第 1 步的 S 锁挡住，等）；
  3) 启动加载接着执行 `GetOpenMoveRequestsAsync` 的 `move_request` 读取（先 join 再按 request_id 读），它要读的行正被归档第 2 步的 X 锁住，等；
  4) 形成环：加载持有 `claim_fence.S` 等 `move_request.S`；归档持有 `move_request.X` 等 `claim_fence.X`，SQL Server 报 1205 并选一方回滚。
- 证据：`GetClaimFencesAsync` 的 `Slock` 在 READ COMMITTED 下不是“语句结束就放”的普通 S 锁，它是 `HOLDLOCK`，持到事务结束（`MssqlDapperSchema.cs:523`）；`PersistentKernelStore.LoadAsync` 的返回顺序把 `GetOpenMoveRequestsAsync` 放在取 fence 之后（`PersistentKernelStore.cs:241-242`）；`ArchiveFinishedAsync` 的删除顺序是先 move 后 fence（`KernelJobRepository.cs:227-238`）；两处都没有 `NoLock`（本就不能加）。RCSI/SNAPSHOT 均 OFF（`_主审自审-数据库死锁线索.md:5-9`）。
- 后果：启动失败或归档失败后重试（`PersistentKernelStore.Tx` 的 `replayable:true`、`CommandBus` 对非 `WorkUnitCommand` 的归档命令也会重试一次），所以通常能自愈，但会把启动时间/归档延迟拉长；若重试仍撞上（归档事务较长或启动恰逢重启），启动可能在 `PersistentKernelStore.LoadAsync` 抛异常，而此前的 `AcquireWriterAsync` 已经把写权令牌加一（D03-2），旧实例被挡、新实例起不来，需要人工再启动。归档事务本身还包含审计/出箱迁移，回滚/重试成本更大。
- 反查：`ArchiveFinishedAsync` 已经过滤“行走请求仍 Admitted / 认领没有 fence”的作业，但这只避免归档这些作业，不改变“先删 move 再删 fence”的顺序；`GetClaimFencesAsync` 的 HOLDLOCK 本意是读一致，但 `LoadAsync` 本来就是多个 READ COMMITTED 语句、不是快照；`GetOpenMoveRequestsAsync` 注释“不加 NoLock”是对的决定读，不能靠脏读绕过；`KernelIo.LoadAsync` 的 5 秒 BoundedWait 只包住等待，不阻止底层事务继续持锁。该 `GetOpenMoveRequestsAsync` 的 WHERE 带 OR（`Admitted` 或 fence 缺失），实际计划是否扫到归档删除的 `move_request` 行需执行计划确认；若计划只按 `Admitted` 索引走而不碰被删行，则本环不触发、只剩普通等待。
- 建议：把启动加载的读顺序改为“先取全部要用的 `move_request`/`claim_fence`，最后再拿 fence 的 HOLDLOCK”，或让归档在删除 `claim_fence` 之前不要先删 `move_request`（顺序反过来：fence 先删，move 后删；归档的 open 判断已在删前算完）；更根本的是不要在多语句恢复读上依赖 HOLDLOCK 做一致性：用快照隔离/单条查询，或把 `GetClaimFencesAsync` 改为普通读（在单写者 + 无并发归档的情况下风险可评估）。补一条并发启动加载与归档的注入测试。
- 复现/状态：已由代码证明锁顺序有环（前提是归档事务在加载取完 fence 后、读 move 前完成 move 删除并卡在 fence 删除；需要时序重叠）；未在数据库上注入复现，频率待压测/待确认（见待确认 1）。

### A11-2【中】审计/告警写入不校验本会话写权，旧会话排空时用库里的新令牌算幂等号，唯一索引会吞掉新会话审计（可能与主审 A16 重复）

- 位置：
  - `RCS.Domain.Kernel/Services/PersistentKernelAuditSink.cs:39-43`（`WriteAsync` 只设超时）、`:48-66`（`WriteAuditAsync`：`GetFencingTokenAsync` 拿到的是**当前库里的令牌**，用它和本会话 `e.Seq` 算 `operation_id`）、`:72-96`（告警/复位也不校验令牌）；
  - `RCS.Infrastructure.Repository/KernelAuditRepository.cs:26-33`（`GetFencingTokenAsync` 只读、无锁、无比较）、`:36-44`（存在即返回，不插入）；
  - `RCS.Domain.Kernel/Runtime/KernelJournal.cs:17/65-70`（审计序号每个会话从 0 开始）；
  - `RCS.Domain.Kernel/Runtime/HostOutbox.cs:63-68/79-96`（`Complete` 只是 `TryComplete`，发布任务继续排空，未等待）；
  - `RCS.Domain.Kernel/KernelSession.cs:152-166`（停机只等派车/存队列/作业，不等审计发布任务）；
  - `RCS.Infrastructure.Database/Repository/Default/Migrations/Scripts/SqlServer/KERNEL_INDEXES@001.sql:52-54`（`UQ_kernel_audit_op_kind`）。
- 触发步骤：
  1) 内核会话 A 停止时审计通道里还有未写完的审计/告警（库慢、告警多或恰好停机前产生）；`HostOutbox.Complete` 让发布任务继续排空，但 `KernelSession.DisposeAsync` 不等待它（只等 StoreQueue、JobStore）；
  2) 新会话 B 启动，`AcquireWriterAsync` 把 `site_runtime.fencing_token` 加一（`PersistentKernelStore.cs:81-124`）；B 的审计序号也从 `_auditSeq=1` 开始；
  3) A 的发布任务此时调用 `WriteAuditAsync`，`GetFencingTokenAsync` 读到的是 B 的新令牌，于是 A 的 `seq=1` 与 B 的 `seq=1` 算出同一个 `operation_id`（`AuditOperationId`，`:68-70`）；唯一索引键还含 `kind`，所以只有两边事件类型（`kind`=类名）也相同才会冲突；
  4) 两边都经过 `AuditExistsForUpdateAsync`（`UHoldLock` 锁住同名唯一键）：先到者插入，后到者看到已存在直接 return；后到者的那条审计被静默丢弃。若 B 先插入，A 的旧事件被丢；若 A 先插入，B 的对应 kind/序号审计被丢。即使 `kind` 不同不发生冲突，A 的事件也会被记成 B 的令牌，来源错。
- 证据：`PersistentKernelAuditSink` 只有 `IBackgroundWorkUnit` 和 `KernelOptions`，没有本会话令牌，也没有类似 `PersistentKernelStore.CheckFence` 的比较；`KernelJournal` 序号按会话重置；持久库/任务库写入有令牌检查（`PersistentKernelStore.cs:69-77`、`PersistentDeviceTaskStore.cs:39-41`），唯独审计/告警/人工操作日志没有。用户规则只明确“作业库不加写权核对”，不是审计。
- 后果：重启/接管窗口内旧会话的事件会写到新令牌下；若两边同 kind、同序号，先到者占位会让新会话的那条审计永久缺失（恢复期间新会话产生的车辆状态/路线状态类审计首几条最容易被撞）；`kernel_audit` 是审计追踪依据，丢了不会影响车动作但查账会少事件、严重时会错查为“没有发生过”。属于“账/记录对不上”。
- 反查：`GetFencingTokenAsync` 是唯一看似“核对”的地方，实际只用于生成去重号；`UQ_kernel_audit_op_kind` 让重复插入变成静默 return，不会报错也不会告警；`HostOutbox` 的注释明确“队列发完发布任务退出”，没有等待句柄；优雅停机的其余部分（StoreQueue、JobStore）都做了排空，审计通道遗漏。
- 建议：给 `PersistentKernelAuditSink` 注入本会话令牌（构造/绑定，像 `PersistentKernelStore` 的 `_token` 一样）并在写库前比较库里的 fencing_token，旧会话直接跳过并告警；`operation_id` 必须用“产生该事件的那个会话令牌”而不是当前库令牌；停机时等待审计发布任务排空（或把旧队列与令牌一起冻结）。给通道写一个“重启排空+新会话启动”的回归测试。
- 复现/状态：已由代码证明令牌选择与序号重置；触发依赖停机时审计通道有积压，正常快库/空队列不出现。未做真实重启注入，属“代码路径成立、现场频率待确认”。

### A11-3【低】保留期截止按 UTC 日期取整，实际比配置多删最多近 24 小时（可能与主审 A05 清理笔记重复）

- 位置：`RCS.Domain.Kernel/CommandHandlers/DeleteKernelRecordCommandHandler.cs:34-40`（`var before = DateTime.UtcNow.Date.AddDays(-options.HistoryKeepDays);`），配置 `RCS.Presentation.Rest/appsettings.json:27`、`KernelOptions.cs:232-233`。
- 触发步骤：每天 Hangfire `KernelHistoryCleanupJob`（`0 0 18 * * ?` UTC）执行，当前时刻 `UtcNow` 为 2026-12-25 18:00，`HistoryKeepDays=90`；`UtcNow.Date`=2026-12-25 00:00，`before`=2026-09-26 00:00；实际“超过 90 天”的截止应为 2026-09-26 18:00，于是 9 月 26 日凌晨至 18 点的记录也被永久删除。
- 证据：代码用 `Date` 而不是当前时刻；各历史表行按 `at_utc/updated_at_utc/created_at_utc` 与这个 `before` 比较（`KernelRuntimeRepository.cs:265-298`）。这是单次最多近 1 天的提前删除，不会失去正在使用的行（阈值 90 天）。
- 后果：保留期实际可能是 89 天多，审计/历史查询可能刚好少一天边界数据；无业务正确性影响。
- 反查：`HistoryKeepDays` 注释写“超过多少天”，未明确“按天取整”；`KernelHistoryCleanupJob` 按 UTC、`Before` 也按 UTC 日期，时区本身一致，只是少算了当天已过时间。与主审 A05 “清理追不追得上/只删 his”不同点。
- 建议：改成 `DateTime.UtcNow.AddDays(-HistoryKeepDays)`（各表同一时刻、严格 N 天），或明确文档为“按 UTC 整天保留”。
- 复现/状态：已由代码和日期算术证明；影响为低。

### A11-4【低】`Deadlock.Assert` 把 SqlException.Number=60 当死锁（SQL Server 引擎错误号无 60；死锁是 1205）

- 位置：`RCS.Infrastructure.Database/Seedwork/Deadlock.cs:17-23`：`SqlException { Number: 60 or 1205 or 1213 } => true`；使用处 `UnitOfWork.Catch`（`UnitOfWork.cs:59-63`）、`CommandBus` 重试条件（`CommandBus.cs:67`）、`ExceptionFilter`（`RCS.Presentation.Rest/Seedwork/ExceptionFilter.cs:21-27`）。
- 触发步骤：任何 SQL 客户端异常编号为 60（60 不是 SQL Server Database Engine 的错误号；SQL Server 错误 60 在 0–999 的官方列表里没有对应项，Oracle 的 `ORA-00060` 才是死锁）。或者某些仅发生在 Oracle 的用法被误判。`Deadlock.Assert` 返回 true 后：`UnitOfWork.IsDeadlock=true`，非 `WorkUnitCommand` 的命令会在 `CommandBus` 重试一次；Web 请求被 `ExceptionFilter` 返回 555“数据库繁忙，请重试”。
- 证据：官方 SQL Server 数据库引擎错误列表（0–999）从 53 直接到 101，无 60；死锁错误是 1205。`Deadlock.Assert` 的 60 很可能沿用 Oracle 死锁码；本项目是 Microsoft.Data.SqlClient/SQL Server。1213 也一并列出（若无对应 SQL Server 场景也请确认）。
- 后果：把非死锁的网络/客户端错误“数据库繁忙”化，或对非幂等命令多执行一次；不会制造新的死锁。级别低。
- 反查：只有这一处集中判定，`Deadlock.Assert` 同时被 CommandBus 重试和 HTTP 状态码使用；`UnitOfWork.Catch` 收到异常即判，没有二次核对异常号文本。`SqlException` 1205 是本轮主要依赖；建议保留 1205，移除或确认 60/1213。
- 建议：仅把 SQL Server 1205（以及 Postgres 40P01）当死锁；如历史上有其他数据库分支，按数据库驱动分支判断并加测试；把异常号判定写进单测（可构造 SqlException 或直接测分类函数）。
- 复现/状态：已由代码+官方错误号清单证明分类口径；需确认历史上 60 是否有本项目特定来源（见待确认 5）。

### A11-5【低】三条唯一约束名实不符或永不生效（可能与 A10 表结构比对重复）

- 位置：`KernelJobRepository.cs:274-311`（`BuildJobUpdateParameters` 未写 `service_point_key`/`port_key`/`lane_json`）、`PersistentJobStore.cs:307-337`（`ToRow` 也未赋这三列）；`KERNEL_INDEXES@003.sql:5-7`；`KERNEL_INDEXES@001.sql:35-36`；`KernelUserOpRepository.cs:21-28`、`KernelManualCommandHandler.cs:60`、`KERNEL_INDEXES@003.sql:16-17`；快照 `:1046-1047`、`:1202`。
- 触发步骤/证据：
  1) `UQ_kernel_job_active_service_point` 建的键是 `(site_id, service_point_key)`，但全库没有写 `service_point_key` 的代码（只在实体/模型/迁移里出现），值恒为 NULL，筛选唯一索引的条件恒不成立，永远不会拦住同一服务点的第二个活动作业；
  2) `UQ_lease_held_owner` 的键包含 `owner_rms`，只能拦住同车重复持有同一资源，不能拦住“两个持有者同时占同一资源”；跨实例时 DB 不兜底；
  3) `UQ_wcs_user_op_operation` 存在，但每次人工命令用新 `Guid.NewGuid()`（`KernelManualCommandHandler.cs:60`），`ExistsAsync` 先读再写又无锁，实际上没有重复请求号的幂等入口；`UQ` 触发只会在极端的重放/外部写时抛 2601。
- 后果：这些约束看起来是兜底，实际不起保护作用；若以后按注释依赖 `service_point_key` 或“资源独占由唯一索引保证”，会出现重复占资源/重复作业而数据库不报错。当前路径没有直接故障。
- 反查：`KernelPersistenceConverter.ToMoveRequestRow` 等写了很多列，但 `kernel_job` 的这三列从未赋值；`service_point_key` 只在迁移/实体中出现；快照列允许 NULL，筛选索引只在非 NULL 时生效；`UQ_lease_held_owner` 的注释也写明只针对同一持有者。
- 建议：要么把 `service_point_key`/`port_key` 写入补齐（若要服务点互斥），要么删除无用的唯一索引并在迁移注释改写；若资源独占需要 DB 兜底，另建 `(site,layer,kind,resource) WHERE status=0` 的唯一索引（需先确认不会因释放墓碑/版本造成冲突）；人工操作号若要幂等，用前端传的请求号并让唯一索引冲突转成“已处理”，或者删掉 `ExistsAsync` 死代码。
- 复现/状态：已由代码和实际库结构证明（索引存在、列无人写）。

### A11-6【低】清理/归档/作业加载/投影的 CommandTimeout 未统一，归档与投影仍用默认 30 秒，且超时只管单条 SQL 不管整个事务（可能与 A05/A01 重复）

- 位置：
  - 内核写库设超时：`PersistentKernelStore.cs:65-72`（`StoreTimeoutMs`→`SetCommandTimeout`）、`PersistentJobStore.cs:52-60`、`PersistentKernelAuditSink.cs:39-43`；
  - 未设：`PersistentJobStore.LoadAsync`（`:66-72`，`GetActiveJobsAsync`/`GetMaxOutboxSeqAsync`）、`LoadChargeCountsAsync`（`:89-94`）；`ArchiveKernelRecordCommandHandler.cs:27-34`（审计/出箱/作业归档一处事务，未设）；`ArchiveDeviceTaskCommandHandler.cs:25-29`；`PersistentProjectionSink.cs:59`（投影批量，未设）；`PersistentUserOpLog.cs:28-46`；
  - `DeleteKernelRecordCommandHandler.cs:23-28, 34-43`（`DeleteHistoryAsync` 设 300 秒，`DeleteFinishedAsync` 反而用默认）；
  - 默认超时来自 `MssqlDapperContext.cs:34, 66-78`（`CommandTimeout` 为空时 SqlCommand 默认 30 秒）。
- 触发步骤：RCSI 关闭下，投影/归档/启动读若被同时写入（投影与桥接争 `WCS_CELL`；归档与内核争 `kernel_job/kernel_audit/outbox_msg`；旧实例作业库未 fence 时争 `kernel_job`）挡住，会等默认 30 秒；`CommandTimeout` 是逐条 SQL 的，事务内多条 SQL 各 30 秒，单事务可能持锁远超过 5 秒（A01 待确认 4 已就内核写事务指出）。
- 后果：后台归档/投影/启动可能被拖到 30 秒级，持有行锁时间随之变长，进一步拖慢桥接/内核（尤其启动 `PersistentJobStore.LoadAsync` 不在 `KernelIo.LoadAsync` 的 5 秒 BoundedWait 包裹内，见 `KernelIo.cs:25-29` 与 `KernelSessionFactory.cs:197`）。不是直接丢单，但属“明显变慢/启动失败要重试”。
- 反查：内核写、审计已统一用 `StoreTimeoutMs`；归档和投影是单独的 BackgroundWorkUnit，不会继承内核 store 的超时；`KernelHistoryCleanupJob` 用 300 秒缓解扫描，但归档没设；`DeleteKernelRecordCommandHandler` 的 300 秒只在 `History` 分支设置，清 `DeleteFinishedAsync` 时又回到 30 秒。各实现超时口径不一致。
- 建议：给 `PersistentJobStore.LoadAsync/LoadChargeCountsAsync`、归档命令、投影批量统一设一个明确超时（如 `StoreTimeoutMs` 或单独配置）；清理的两个分支各自设置；若要约束整个事务，使用事务级超时/锁超时或在应用层用 CancellationToken 取消并回滚。
- 复现/状态：已由代码证明超时口径差异；实际超时/阻塞时长需在复制库上并发压测确认（本轮不连库做写/压测）。

### A11-7【低】投影/桥接写事务内仍有两处只读查询未加 NOLOCK，RCSI 关闭时会在语句执行期间挡写（不是死锁）

- 位置：`RCS.Infrastructure.Repository/KernelProjectionRepository.cs:41-44`（按 `cell_code` 读 `WCS_CELL` 做 `cell_code_rms` 映射，未加锁）、`:58-61`（按 `rms_id` 读 `rms_vehicles`，未加锁）；`RCS.Infrastructure.Repository/CellCommonRepository.cs:93-98`（`GetCellFromZXY` 按 `cell_code` 读 `WCS_CELL`，未加锁），由 `BusinessTaskRepository.cs:98-136` 在取/放货回写事务里调用。
- 触发步骤：投影批次或业务桥接的取/放货回写开启事务，先执行上述 SELECT；若此时旧 Hangfire/旧作业正按 `cell_code`、`rms_vehicles.rms_id` 更新同一行（X 锁），SELECT 需等待；SELECT 执行期间自己持 S 锁，后面的写（包括另一条投影/桥接/旧设备路径）也会等这条语句完成。RCSI 关闭，没有行版本跳过。
- 证据：两处都没有 `Lock(Lock.NoLock)`；同轮已经把 `BusinessTaskRepository.RowAsync`、`InstructionRepository.GetGroup` 等只读/读后写查询改成 `NoLock`（git diff），这两处遗漏。注意 READ COMMITTED 下普通 SELECT 的 S 锁在**语句结束**即释放，因此这不是 A11-1 那种由 HOLDLOCK 持到事务结束造成的环；影响限于语句执行时间（通常按索引很快，但若被长事务挡住会连带挡后面的写）。`KernelProjectionRepository` 和桥接事务均可用默认 30 秒超时（A11-6）。
- 后果：高峰期投影或取放货回写可能等待旧写入，并让排在后面的写多等这一条 SELECT；属“偶尔变慢/多余等待”，不是掉货或死锁。查询主要读 `cell_code_rms`、`cell_type/double_fork` 等近似静态的地图/货位属性，结果短暂偏旧对分支选择影响有限。
- 反查：`CellCommonRepository` 的后续 UPDATE 都带状态条件（`cell_status != ...`、`is_delete != ...`，`:167-198`），即使读到前一瞬间的状态，条件写也安全；投影的 `realCell` 映射和 `rms_vehicles` 的值会随后被本事务覆盖式写入（`KernelProjectionRepository.cs:82-96`），只读映射适合 `NoLock`。`ScanTasksAsync` 无 `NoLock` 的问题更大但已在主审 A06/D03-1 记录，不重复。
- 建议：给这两处纯查询加 `Lock(Lock.NoLock)` 或从内核已发布地图/缓存取映射；保留同一 `NoLock` 规则时，把“只读查询不加锁”的约定写到仓储代码注释，避免下次继续漏；对确实用于调度决策的读（恢复）不要套用此规则。
- 复现/状态：已由代码证明两处缺 `NoLock`；实际等待长度取决于旧写入的持锁时间，未做压测。

## 待确认

1. **A11-1 的启动加载/归档死锁**：代码锁顺序成立（加载持 `claim_fence` HOLDLOCK 等 `move_request`；归档持 `move_request` X 等 `claim_fence` X），但需要两者在“归档已删 move、加载尚未读 move”的窗口重叠。验证方法：在复制库用两个独立 scope 模拟 `LoadAsync` 的 `GetClaimFencesAsync→GetOpenMoveRequestsAsync` 与 `ArchiveFinishedAsync`，在归档删 `move_request` 后、删 `claim_fence` 前人为延迟，观察 SQL 1205 及哪一方被选为牺牲品；并确认 `CommandBus` 重试后能否收敛。不压测不下结论。
2. **A11-2 的真实窗口**：需要“停机时审计队列非空 + 新会话在旧发布任务排空前取得写权”，并且两边有同 kind、同序号的事件。验证方法：用假 `IKernelAuditSink` 延迟写入，或让旧会话积压同类审计，执行 Stop→Start，检查 `kernel_audit` 是否缺同 kind/同序号的事件。当前只证明代码路径。
3. **主机时区与 `RCS_TASK_TIME_ZONE` 不一致**：`EvasionAdvisor.cs:33` 用 `now.ToLocalTime().Date`、`BusinessBridge.cs:479-481` 用本地时间转 UTC、旧表写 `DateTime.Now`；如果生产主机时区不是 Asia/Singapore，会跨日/跨班偏移。请确认生产 Windows 时区（`Get-TimeZone`）与配置一致；若不一致，需统一到配置时区。
4. **Hangfire cron 下次执行时间**：`KernelHistoryCleanupJob` 在 UTC 18:00 触发（新加坡 02:00），未在 Dashboard 看下一次实际触发时点；以及 `CommandTimeout=300` 的清理批次在真实大数据量下的耗时/锁等待。建议在只读环境的 Dashboard 截图确认。
5. **`Deadlock.Assert` 的 60 是否有历史来源**：若项目从未用 Oracle/旧库驱动，60 可删；若曾有 Oracle 环境，应补 `OracleException` 分支，而不是复用 `SqlException`。另外确认 1213 在 SQL Server 是否有场景（当前看主要是 MySQL/其他库死锁码）。
6. **F12 参数类型的真库执行计划仍未核对**：本轮新改的 `MssqlDapperContext.NormalizeParam`（`:80-124`）把纯 ASCII 单值按 `DbType.AnsiString`、字符串列表按 `DbString(IsAnsi=true)`（`Length` 未设，Dapper 默认 -1/varchar(max)）传；`DateTime` 维持 `DateTime2`。现有 `tests/WmsApi.Tests/DbParameterTests.cs` 只截获 `SqlCommand` 看 DbType，没连真库看执行计划。建议在复制库对 `kernel_job`/`route`/`WCS_CELL`/`rms_tasks_his.end_time` 各跑一次实际执行计划，确认索引仍能 Seek 且没有 `CONVERT_IMPLICIT` 列侧转换；同时确认 `DbString` 的 `Length=-1` 对 `IN` 列表计划无负面影响。
7. **`UQ_kernel_job_active_service_point`**：确认没有外部脚本/旧程序写 `kernel_job.service_point_key`；若确实无写入，应删索引或补写列，避免误以为服务点互斥由 DB 保证。
8. **启动读无 NOLOCK 的阻塞**：`GetActiveJobsAsync`、`DeviceTaskRepository.GetActiveAsync`、`GetClaimFences`（`Slock`）在 RCSI 关闭下会与归档/旧写入互等；当前由单写者规则把风险限制在启动重叠。建议确认生产启动流程确实在旧内核停止后才开始，以及 `PersistentJobStore.LoadAsync` 的超时是否要纳入 `BoundedWait`。

## 跨范围线索（交给其它对话）

- **A16（启动写权恢复）**：A11-2 的审计/告警/人工操作日志写库均不核对本会话令牌；`KernelSession.DisposeAsync` 不等待 `HostOutbox` 审计发布任务；`PersistentUserOpLog` 也不校验令牌（`:28-46`）；另有 `site_runtime.writer_heartbeat_utc`/`version` 取得写权后不刷新（见时间清单）。与 A16 的写权/重启恢复合并看，避免重复修。
- **D01（数据库死锁专项）**：A11-1 的 `claim_fence`/`move_request` 环；另有 `KernelAuditRepository.ArchiveAuditAsync`（无 NOLOCK 选行后插入历史并删实时）与审计写入 UHoldLock 的相互等待、归档命令三表共用一个事务的持锁时长，请 D01 纳入全局锁顺序表。
- **A05（推送通道与归档清理）**：A11-3 的保留期按日期取整；A11-6 的归档/清理超时口径；`outbox_msg_his`/`move_request_his` 没有时间列索引导致清理全表扫（主审已记）与归档事务持锁。
- **A10（表结构）**：A11-5 的 `service_point_key` 未写、`UQ_lease_held_owner` 只按 owner、设施隔离无唯一索引；请与表结构/迁移比对合并。
- **D04（仓储与 SQL 正确性）**：待确认 6 的参数类型执行计划；以及 `KernelJobRepository.GetChargeEndsAsync`（按 `end_utc` 过滤但只有 `(start_utc,rms_id)` 索引）、`GetMaxOutboxSeqAsync`（`outbox_msg` 无 `(site,seq)` 索引，`outbox_msg_his` 有）等索引匹配问题。
