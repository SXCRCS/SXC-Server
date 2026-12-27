# A06 业务单与 WMS 双库

- 审查范围：`RCS.Domain.Kernel/Services/BusinessTaskService.cs`、`RCS.Domain.Kernel/Legacy/BusinessBridge.cs`（DB 写入部分）、`RCS.Infrastructure.Repository/BusinessTaskRepository.cs`、`RMSTaskRepository.cs`、`RMSTaskHisRepository.cs`、`RmsInstructionsRepository.cs`、`CellCommonRepository.cs`、`RCS.Infrastructure.Repository/UnitOfWork.cs`、`RCS.Domain.Seedwork/CommandBus.cs`、`RCS.Infrastructure.Interface/Wms/IntermediateDbClient.cs`、`RCS.Domain.Interface/EventHandlers/SyncOutput*`、`RCS.Presentation.Rest/appsettings.json` 的 Default / Wms 两个连接。
- 实际看过的主要文件 / diff：上述文件的当前代码；重点 diff 为 `BusinessBridge.cs`（+378/−151 左右）、`BusinessTaskService.cs`、`BusinessTaskRepository.cs`、`RMSTaskHisRepository.cs`、`RMSTaskRepository.cs`；另读 `AbstractDatabase.cs`、`DatabaseCollection.cs`、`WorkUnit.cs`、`WorkUnitCommand.cs`、`EventBus.cs`、`Notification.cs`、`InstructionRepository.cs`、`ManualDeleteCommandHandler.cs`、`ManualDeleteRmsTaskCommandHandler.cs`、`ManualCompleteCommandHandler.cs`、五个 `SyncOutputExecutingEventHandler_Wms_*`、`tests/WmsApi.Tests/Program.cs`、`tests/ManualCommand.Tests/PickupTests.cs`。
- 结论摘要：中 6、低 2。最重要的一句：`UnitOfWork.Exit` 按连接顺序逐个提交（Default 先、Wms 后，见 §1），取消/收尾在 Default 提交成功后若 WMS 提交失败会丢 WMS 终态回告且不再补；本轮新改的 WMS“开始执行”后台回告与取消可并发，且锁顺序与取消/改终点相反，具备形成死锁环的条件。
- 只读核实：本轮用只读 SELECT 查询本机库，得到 `is_read_committed_snapshot_on=False`、`snapshot_isolation_state=OFF`、`compatibility_level=130`（与主审给的事实一致）。代码里未发现 `SET TRANSACTION ISOLATION LEVEL` 的全局设置，连接串也未指定 IsolationLevel，业务连接即 SQL Server 默认 READ COMMITTED，因此读会挡写、写会挡读。未修改任何源码、配置、测试或数据库。

## 0. 事实基线（连接、会话、提交）

1. 当前 `RCS.Presentation.Rest/appsettings.json:196-206` 的 `Database:Default` 与 `Database:Wms` 指向同一个库 `SSRCS_SXC_NEW_TEST`（两行 ConnectionString 见 `:199`、`:204`），但 DI 分别注册为两个 Scoped 的 `IDefaultDb` / `IWmsDb`（`RCS.Infrastructure.Database/Repository/DependencyInjection.cs:20-22`），各自有自己的 `_context` 和事务（`AbstractDatabase.cs:11-16、40-59`）。所以本轮的“双库提交”实际是**同一个库上的两个独立连接、两个独立事务**：既没有 2PC，锁冲突也会在两个连接之间真实发生。
2. `AbstractDatabase.Context` 第一次取上下文时新建连接并把当前数据库对象加入 `IDatabaseCollection`（`AbstractDatabase.cs:44-51`）；`DatabaseCollection` 就是 `List<IDatabase>`（`DatabaseCollection.cs:8-10`）。因此 `UnitOfWork.Exit` 的 `foreach (var item in databaseCollection) item.Save()`（`UnitOfWork.cs:45-54`）按“本工作单元第一次访问数据库的先后”提交。
3. 本轮所有业务双写入口都先碰 Default、后碰 Wms：`StartedAsync` 先 `IsNotStartedAsync`（`BusinessTaskService.cs:50`，Default）再 WMS；`DroppedAsync` 先 `UpdateCellsForDropoffAsync`（`:70`，Default）；`FinishAsync` 先 `CompleteTaskAndAdvanceInstructionsAsync`（`:96`，Default）；`CancelledAsync` 先 `CancelTaskRecordsAsync`（`:106`，Default）；`ChangeEndAsync` 先 `ChangeEndAsync` 仓储（`:119`）。因此提交顺序**一律是 Default 先、Wms 后**，半写窗口只可能是“Default 已提交、Wms 提交失败”。
4. `Save()` 只调 `Transaction.Commit()`，失败不重试、不回滚已提交项（`AbstractDatabase.cs:80-87`）；`Dispose`/`Flush` 也只丢弃剩余事务（`:69-99`）。`CommandBus` 的 `TryExit` 捕获提交异常后抛给调用方（`CommandBus.cs:134-146`），不重放；`WorkUnitCommand` 未传 `replayable:true` 时死锁也不重试（`CommandBus.cs:67`、`BusinessTaskService` 所有 `uow.Execute` 调用）。
5. `SyncOutput` 在同一个工作单元作用域内嵌套执行：`SharedService.SyncOutput` → `commandBus.Execute`（`RCS.Domain.Interface/SharedService.cs:41-58`），`SyncOutputCommandHandler` 再 `Trigger` 事件，WMS 事件处理器用同一个 Scoped 的 `IWmsClient`/`IWmsDb`（`RCS.Domain.Interface/EventHandlers/SyncOutputExecutingEventHandler_Wms_(011)VehicleExecute.cs:20-34` 等）写入 Wms 连接。WMS 事件处理器把异常吞成 `commandBus.Notify`（同上），外层 `WorkUnit` 因通知数增加而抛“业务回写失败（已回滚）”（`WorkUnit.cs:23-45`）。这解释了前两轮第 9.5 条“写入阶段失败会整步回滚、下一轮重做”为什么成立；**它挡不住提交阶段 Default 已提交之后的失败**。
6. WMS 控制单的写方法：`VehicleExecuteTask` 有 `CONTROL_STATUS < 900`（`IntermediateDbClient.cs:592-599`）；`VehicleCompleteTask` 只有 `CONTROL_ID`（`:610-616`）；`CancelTask`、`CompleteTask` 也无当前状态条件（`:632-642`、`:647-657`）；`DeleteIO` 仅在 `CONTROL_STATUS < 900` 时先 `CancelTask` 归档，否则直接删行（`:577-590`）。

## 1. 双库事务与锁顺序表

### 1.1 一个业务操作里的写集与提交

| 操作 | Default 连接写的表（事务内先后） | Wms 连接写的表 | 事务内锁获取顺序 | 提交顺序 | Default 已提交、Wms 提交失败的结果 |
|---|---|---|---|---|---|
| `StartedAsync` | 先 NOLOCK 读 `rms_tasks`；后按 `Task_id` 更新 `rms_tasks.start_time`（`BusinessTaskRepository.cs:84-95`） | `IO_CONTROL`（`VehicleExecuteTask` 写 11） | **WMS → Default** | Default → Wms | `start_time` 已写，WMS 11 丢失；重试被 `IsNotStartedAsync` 短路（A06-2） |
| `PickedUpAsync` | `WCS_CELL`（`BusinessTaskRepository.cs:98-117`） | 无 | Default | Default | 不涉及 Wms |
| `DroppedAsync` | `WCS_CELL`（状态/条码，`:120-136`） | `IO_CONTROL`（`VehicleCompleteTask` 写 12） | Default → WMS | Default → Wms | 货位已写、WMS 仍非 12；作业未完成、行还在，桥接下一拍会重做 `DroppedAsync`，可收敛（但见 A06-6 的状态守卫） |
| `FinishAsync` | `rms_tasks_his`、`rms_instructions`、`rms_tasks`、`T_DEVICE_TASK`（`BusinessTaskRepository.cs:148-174`） | `IO_CONTROL.CONTROL_REMARK`（`UpdateRemark`，写车号；`IntermediateDbClient.cs:284-293`） | Default → WMS | Default → Wms | 业务行已删、指令已推进，WMS 车号备注丢失；行已不在，桥接无法补（A06-3） |
| `CancelledAsync` | `T_DEVICE_TASK` 删除/解锁、`rms_tasks_his`、`rms_instructions`、`rms_tasks`（`BusinessTaskRepository.cs:210-242`） | `IO_CONTROL` 900、`IO_CONTROL_HIS`（`CancelTask`/`ArchiveTask`，`IntermediateDbClient.cs:632-642、854-895`） | **Default → WMS** | Default → Wms | 指令组和 `rms_tasks` 已删，WMS 未取消、未归档；重试时 `CancelTaskRecordsAsync` 已无指令组，返回 false 直接退出（A06-1） |
| `ChangeEndAsync` | 先 NOLOCK 读 `rms_tasks`，再改 `End_Cell/End_Device/End_Z`（`BusinessTaskRepository.cs:195-207`） | `IO_CONTROL.END_DEVICE_CODE` | **Default → WMS** | Default → Wms | 本地终点已改、WMS 未改；桥接把作业终点回退再重写旧终点（`BusinessBridge.cs:406-424`），请求的新终点最终丢失 |
| `FailedAsync` | 无 | `IO_CONTROL.ERROR_TEXT`（`FailTask`，`:622-627`） | WMS | Wms | 只影响 Fail；`_failed` 缓存未更新时可重试 |
| `ScanAsync` | 无 NOLOCK 读 `rms_tasks`（`BusinessTaskRepository.cs:44-49`） | 无 NOLOCK 读 `IO_CONTROL`（`:176-184`） | Default 读 → WMS 读 | Default → Wms | 只读事务，无写入；但读锁会互相挡（A06-5） |

> 结论：当前配置下两连接同库，`Default` 先提交的设计把“业务结果”固定为“先落地”；WMS 的每条回告都是“最后一步”。写入阶段的 WMS 异常会整步回滚（前两轮 9.5 仍成立），**提交阶段的 WMS 异常不会**。

### 1.2 锁获取顺序与可能的环

| 路径 | 先持有的 X 锁（连接） | 随后需要的 X 锁（连接） |
|---|---|---|
| 开始回告 `StartedAsync` | `IO_CONTROL`（Wms） | `rms_tasks`（Default） |
| 取消 `CancelledAsync` | 指令组/`rms_instructions`/`rms_tasks`（Default） | `IO_CONTROL`（Wms） |
| 收尾 `FinishAsync` | `rms_tasks` 及指令组（Default） | `IO_CONTROL`（Wms，写车号） |
| 改终点 `ChangeEndAsync` | `rms_tasks`（Default） | `IO_CONTROL`（Wms） |
| 放货 `DroppedAsync` | `WCS_CELL`（Default） | `IO_CONTROL`（Wms） |

- **环 1（本轮重点）**：`StartedAsync`（IO_CONTROL → rms_tasks）与 `CancelledAsync`（rms_tasks → IO_CONTROL）反向；两者都在同一库，可形成 A 等 B、B 等 A 的死锁。见 A06-4。`ChangeEndAsync` 与 `StartedAsync` 同理（更窄：仅作业 New/ManualRequired/Holding 且 `start_time` 仍为空时）。
- **环 2 已排除**：`StartedAsync` 与 `FinishAsync` 反向，但 `FinishDropoffAsync` 开头先 `StopStart`（`BusinessBridge.cs:727`），在途开始回告没结束时不进入放货/收尾写入；同进程内不构成环。**取消/改终点没有这一层保护**。
- **不成环**：`StartedAsync` 与 `DroppedAsync` 只共享 `IO_CONTROL` 行；“放货”等 IO 不持有 `rms_tasks`，`StartedAsync` 等不到对方持有的行，不形成环。
- `VehicleCompleteTask`/`VehicleExecuteTask` 等 WMS 终态写入不持有 Default 锁；它们本身不制造环，但会覆盖状态，见 A06-6、A06-7。

### 1.3 锁持有时间（外部库慢时业务行锁多久）

- `BusinessTaskService` 没有设置 `IDatabase.CommandTimeout`；`MssqlDapperContext` 把 `CommandTimeout = null` 直接交给 Dapper（`MssqlDapperContext.cs:34、65-78`），即 `SqlCommand` 默认 30 秒。WMS 连接上的一条 UPDATE 若被外部锁挡住，最长等 30 秒。
- `CancelledAsync`/`FinishAsync`/`DroppedAsync` 都在同一个 Default 事务里先改本地表、后写 WMS；Default 的 X 锁要持到该 UoW 结束（即 WMS 语句完成并返回、然后 `Exit` 提交）才释放。也就是**最坏情况下业务行/货位行锁会被 WMS 拖住约 30 秒**。`WriteAsync` 的 200ms（`BusinessBridge.cs:136、169-175`）只是桥接当前拍愿不愿意继续等，**不释放后台写任务的事务**，下一拍对同一张单还会排在它后面。
- `ScanTasksAsync` 在 READ COMMITTED、RCSI 关闭下读 `rms_tasks` 全表，会被这些未提交 X 锁挡住；它自己读时持有的 S 锁也会挡同一时间段内到达的写。详见 A06-5。

## 问题

### A06-1【中】取消：默认库已删行/指令组，WMS 提交失败后不再补取消（可能与主审笔记重复：A06-1）

- 位置：`RCS.Domain.Kernel/Services/BusinessTaskService.cs:103-110`（`CancelledAsync`，`CancelTaskRecordsAsync` 成功才发 WMS，`:106-109`）；`RCS.Infrastructure.Repository/BusinessTaskRepository.cs:210-219`（`CancelTaskRecordsAsync` 先删指令组、归档、删 `rms_tasks`）、`:225-242`（`DeleteInstructionGroupAsync` 删除/解锁/减路径负载）；`RCS.Infrastructure.Repository/UnitOfWork.cs:45-54`；`RCS.Infrastructure.Database/Repository/AbstractDatabase.cs:80-87`。
- 触发步骤：1) 操作员在四向车页面点“取消作业”，`ManualDeleteRmsTaskCommandHandler.cs:40` 把 `rms_tasks.status` 写 900，或由其他入口写 900；2) 桥接下一拍 `BusinessBridge.BoundRowAsync:486-501` 作废作业后调用 `_repo.CancelledAsync`；3) `CancelTaskRecordsAsync` 在 Default 连接删除 `T_DEVICE_TASK` 指令组、写 `rms_tasks_his`、删 `rms_instructions`、删 `rms_tasks`（`:214-217`）；4) 随后 `SyncOutput("WMS","Cancel")` 在 Wms 连接执行 `CancelTask` 写 900/归档；5) Default 连接先 `Save()` 提交成功，Wms 连接 `Save()` 抛异常（连接断、超时、进程在两次 `Save()` 之间退出等）。
- 证据：`CancelTaskRecordsAsync` 最后一步 `DeleteRmsTask` 之后就返回 true；WMS 取消是 `CancelledAsync` 的下一句。提交失败后，下一次扫描看不到 `rms_tasks` 行；即便仍以旧对象重试，`CancelTaskRecordsAsync` 的 `DeleteInstructionGroupAsync`（`:225-242`）因为指令组已删、`.Any(...)` 为 false 返回 false，`BusinessTaskService.cs:106` 直接 `return`，不会再发 WMS Cancel。该判断有测试保护（`tests/WmsApi.Tests/Program.cs:302-307` 确认“指令组已被整组删除：不重复通知 WMS”），所以不能指望上层重试。`WorkUnitCommand` 未传 `replayable`，`CommandBus.cs:67-101` 的死锁重试不会重放它。
- 后果：本地业务单、指令组、`rms_tasks` 都已消失；WMS 控制单仍停在取消前的状态（可能仍是 0/7/10/11），既不 900 也不归档。WMS 侧会认为该单还在执行，现场只能人工清理；后续 `GetOpenControlsAsync` 仍会把这个控制单算作未完成（`BusinessTaskRepository.cs:176-184`），影响待出/待入库规划。属于“账对不上、需要人工处理”，若 WMS 强依赖 900 收尾可能升级为高。
- 反查：写入阶段（WMS UPDATE 语句本身失败）会被事件处理器转成通知，`WorkUnit` 抛“业务回写失败（已回滚）”，Default 的删除和 WMS 都会回滚（前两轮 9.5）；上述问题只在“Default 已提交”的提交窗口。没有事务日志/Outbox；`OrphanAsync`（`BusinessBridge.cs:741-761`）只处理作业，不会重发 WMS 取消；删除本地行前没有写“待取消/待回告”标记。`tests/WmsApi.Tests/Program.cs:288-307` 只验证步骤顺序与“组已删不重复通知”，没有提交失败注入。
- 建议：若 Default 与 Wms 仍是同库，直接用一条连接/一个事务；若将来确为两库，则把 WMS 取消改为持久化 Outbox（和本地删除同事务落一条待发记录，后台按任务号幂等重试）；或者保留本地行直到 WMS 取消成功，只标“取消收尾中”而不是先删行。重试判断不能只依赖“指令组还在”，应同时看业务行状态/一个持久化的取消标记。
- 复现/状态：默认库与 Wms 两连接的提交顺序已由代码证明；提交失败窗口未做故障注入（按只读规矩不写库），未复现。

### A06-2【中】开始执行：WMS 先写、默认库后写；Default 提交成功后 WMS 失败会被 `start_time` 永久短路

- 位置：`RCS.Domain.Kernel/Services/BusinessTaskService.cs:47-58`（`:50` 读 `IsNotStartedAsync`，`:53-55` WMS `VehicleExecute`，`:57` 写 `start_time`）；`RCS.Infrastructure.Repository/BusinessTaskRepository.cs:84-95`；`RCS.Domain.Kernel/Legacy/BusinessBridge.cs:198-217`（`ReportStart`，`:211-216` 启动后台任务）、`:650`（调用）；`RCS.Domain.Kernel/Runtime/Ports/IBusinessTaskPort.cs:10`。
- 触发步骤：1) 作业 `Dispatched`，`FollowAsync` 调 `ReportStart`，后台 `StartedAsync` 第一次执行；2) `IsNotStartedAsync` 为真，Wms 连接 `VehicleExecuteTask` 写 11；3) Default 连接随后写 `start_time`；4) `UnitOfWork.Exit` 先提交 Default 成功、再提交 Wms 失败（或进程在两次提交间退出）；5) `StartedAsync` 抛错，`ReportStart` 记录失败并 5 秒后重试；6) 重试时 `IsNotStartedAsync` 读到 `start_time` 已非空（`:50`），直接返回成功，`ReportStart` 置 `Done`。
- 证据：提交顺序同 §0.3；`start_time` 是唯一跨重启的“已回告”判据，但它在 Wms 之前写入并且先于 Wms 提交。`IBusinessTaskPort.cs:10` 注释要求“没成功就抛错、什么都没写”，实际在提交窗口会出现“本地已写、WMS 未写”。`VehicleExecuteTask` 的 `<900` 无法补救（没有 11 是因为根本没执行到/被回滚）。`tests/WmsApi.Tests/Program.cs:309-325` 只验证“先 WMS 后本地”和“写过不再回告”，用的都是假工作单元，不覆盖提交失败。
- 后果：WMS 控制单收不到“开始执行(11)”，但本地 `start_time` 已写；桥接再也不会重试。后续即使正常放货写 12，WMS 也会从 0/7/10 直接跳到 12；若该单被取消/失败，WMS 侧开始时数据也缺失。不会导致重复执行或货位错误，但 WMS 账与现场记录不一致，属于中等。
- 反查：`ReportStart` 的“每 5 秒重试直到成功”只在 `StartedAsync` 抛错时成立；本地 `start_time` 先提交后，重试直接成功。`StopStart` 只保证放货前等开始任务结束（`BusinessBridge.cs:220-225、727`），不修复这个提交窗口。`UnitOfWork` 没有 WMS 专用补偿或 Outbox。
- 建议：把“是否已写 `start_time`”和“是否已回告 WMS”分开持久化（例如用一个 `wms_started` 标记，回告成功后才置位；或先写本地 `start_time`，让 WMS 回告由后台按 `start_time` 是否已置但未回告来重试）；若坚持先回告，则回告成功后再以独立事务写 `start_time` 并允许 `start_time` 重试。提交顺序也要与失败可重试性一致（哪个库先提交，另一个失败后不能靠对方的守卫短路）。
- 复现/状态：默认库先提交的顺序由代码证明；只在“Default 提交成功后 Wms 提交失败/进程退出”窗口出现，未做故障注入。

### A06-3【中】收尾：Default 已删行，WMS 车号备注失败后无法补（可能与主审笔记重复：A06-2）

- 位置：`RCS.Domain.Kernel/Services/BusinessTaskService.cs:93-101`（`:96` 本地归档/删行，`:98-100` `SyncOutput("WCS","UpdateVehicle")`）；`RCS.Infrastructure.Repository/BusinessTaskRepository.cs:148-174`；`RCS.Domain.Kernel/Legacy/BusinessBridge.cs:725-736`（`:728-731` 先放货/收尾，再 `Forget`、`ConfirmDropoff`）、`:741-761`（`OrphanAsync`）；`RCS.Domain.Interface/EventHandlers/(e.g.)SyncOutputExecutingEventHandler_Wcs_UpdateVehicle.cs:24-34`；`IntermediateDbClient.cs:284-293`（`UpdateRemark` 写 `CONTROL_REMARK`）。
- 触发步骤：1) 放货完成，`FinishDropoffAsync` 调 `DroppedAsync`（WMS 12 已写）成功；2) 调 `FinishAsync`：`CompleteTaskAndAdvanceInstructionsAsync` 归档 `rms_tasks_his`、删 `rms_instructions`/`rms_tasks`、推进 `T_DEVICE_TASK`；3) Default 提交成功，WCS 连接 `UpdateRemark` 写车号备注失败/进程在两次提交间退出；4) `rms_tasks` 行已删，重启或下一拍扫描不会再看到这行，无法补回。
- 证据：`UpdateRemark` 的 `Where(CONTROL_ID == ...)` 不检查影响行数，写入 0 行也不报错；`OrphanAsync` 在业务行消失后只做放货确认/取消，不写 `CONTROL_REMARK`；`FollowAsync` 依赖 `_byJob` 中存在业务行才处理（`BusinessBridge.cs:633-637`）。`tests` 没有“行已删、WMS 备注失败后重启”的用例。
- 后果：WMS 控制单已到 12，但缺少“车号”备注；如果现场用 `CONTROL_REMARK` 追溯车号/做报表，会缺少信息。放货本身和货位已正确，影响比取消轻。属于“账对不上（备注）”。
- 反查：WMS 语句阶段的失败会整步回滚并重试（前 9.5）；这里仍是提交窗口。`FinishAsync` 先用 `RelativeTaskNo == -1` 跳过备注，只对 `-1` 有效；其他相对任务号写 0 行也必须到。`FinishDropoffAsync` 删除行后没有写任何待补备注记录。
- 建议：把 WMS 备注写入与删行放在同一原子事务（同库则共用一条连接），或保留“已完成待补 WMS 备注”的状态/Outbox；`UpdateRemark` 返回影响行数并在 0 行时告警/重试。
- 复现/状态：提交顺序由代码证明；未做故障注入。

### A06-4【中】后台“开始执行”与取消/改终点可并发，锁顺序相反，具备死锁环（新；D03-1 未覆盖锁顺序这一层）

- 位置：`RCS.Domain.Kernel/Legacy/BusinessBridge.cs:51`（`_gate`）、`:56`（`_starts`）、`:138`（`_writers`）、`:192`（`_starters`）、`:198-217`（`ReportStart` 用 `Task.Run` 启动 `StartedAsync`，不经过 `_gate`/`_writers`）、`:220-225`（`StopStart`）、`:486-501`（取消时调 `CancelledAsync`）、`:650`（`ReportStart` 触发条件）、`:727`（只在放货前 `StopStart`）；`RCS.Domain.Kernel/Services/BusinessTaskService.cs:50-57` 与 `:106-109`；`RCS.Infrastructure.Repository/BusinessTaskRepository.cs:210-218`；`RCS.Domain.Seedwork/CommandBus.cs:67-101`。
- 触发步骤（以取消为例）：1) 作业 `RMS-x` 处于 `Dispatched`，`FollowAsync` 调 `ReportStart`，后台线程开始执行 `StartedAsync`（独立作用域/两个连接），不持有桥接的 `_gate`；2) `StartedAsync` 先在 Wms 连接更新 `IO_CONTROL`（`VehicleExecuteTask`，对控制单行加 X 锁，`:53-55`），随后才去 Default 连接写 `rms_tasks.start_time`（`:57`）；3) 在这两步之间（或同一时段），业务行被写成 900（如 `MarkCancelledAsync` `BusinessBridge.cs:96`，或页面上取消），桥接下一拍 `BoundRowAsync:490-497` 调用 `CancelledAsync`；4) `CancelTaskRecordsAsync` 在 Default 连接删除指令、归档、`DeleteRmsTask` 删 `rms_tasks`（先拿到该行 X 锁，`BusinessTaskRepository.cs:214-217`），然后才在 Wms 连接发 `Cancel`（`:106-108`）；5) 两边的 X 锁互相等待：Started 持 `IO_CONTROL` 等 `rms_tasks`，Cancel 持 `rms_tasks` 等 `IO_CONTROL`。
- 证据：`_starts` 的启动在 `Task.Run` 里（`:212-216`），只受 `_starters(4)` 名额限制，不进入 `_writers`/`_writes` 的单据写队列；`_gate` 只在 `TickAsync`/`ManualStepOnceAsync`/`ChangeEndAsync`/`MarkCancelledAsync` 等同步入口持有，后台 `StartedAsync` 不取它。`StopStart` 只在 `FinishDropoffAsync` 开头调用（`:727`），`CancelledAsync`/`ChangeEndAsync` 都不等开始回告。`WriteAsync`（`:153-184`）确实能保证“同一 jobId 的下一次写”排在旧写之后，但开始回告根本不走 `WriteAsync`。两边连同一个库、RCSI 关闭，锁会真实阻塞；`VehicleComplete`/`CancelTask` 的注释也说明这是双连接写。
- 后果：SQL Server 会检测到 1205 并回滚一方；`SyncOutput` 事件处理器会把 WMS 侧的 1205 转成通知，外层 `WorkUnitCommand` 不能靠 `CommandBus` 死锁重试（未标记 replayable），只能靠桥接下一拍/下一个 5 秒重试；最坏情况下取消所在的桥接 tick 被锁等待拖住（最长到死锁检测/超时），表现为本单取消延迟、WMS“开始执行”延迟、日志出现死锁。两侧最终多能自愈，未发现会永久写错。实际触发窗口较窄：`StartedAsync` 的 WMS 更新与本地更新之间只有一次 NOLOCK 读的间隔，取消要先删行再到 WMS；但后台 Task 与桥接 tick 没有任何顺序约束，WMS 稍慢/线程调度错开就能排进这个窗口，不能因为窗口窄就忽略锁顺序反转。
- 反查：`StopStart` 挡住 `Started` 与 `FinishDropoff`；`Started` 与 `Dropped` 无环；但 `CancelledAsync`/`ChangeEndAsync` 没有对应保护。`tests/ManualCommand.Tests/PickupTests.cs:1220-1231` 只测“开始回告卡住时放货等它”，`:1241-1251` 只测“单子取消、开始记录清掉”，没有“开始回告在途时取消”的用例；`tests` 没有两连接并发压测。
- 建议：优先让同一库使用一条连接/一个事务（可从根本上消灭这类跨连接锁环）；若必须两连接，把取消/改终点也做成“先等/取消开始回告”或把开始回告纳入同一 `WriteAsync` 队列（注意用户已同意“开始回告不挡取货”，所以只让取消/收尾/改终点等它，不要让取货等它）；或者把“开始执行”改成持久化的待发 WMS 记录，由后台独立按序发，不再持有 Default 行锁与 WMS 行锁反向。另建议给 `VehicleExecuteTask`/`VehicleCompleteTask` 等设置短命令超时与绑定顺序回归测试。
- 复现/状态：并发能力和锁获取顺序由代码证明；实际死锁未做写库压测（按只读规矩），待真库并发验证。

### A06-5【中】`ScanTasksAsync` 无 NOLOCK；RCSI 关闭下扫描会被长写事务挡住，也挡住写（可能与主审笔记重复：A06-4；D03-1）

- 位置：`RCS.Infrastructure.Repository/BusinessTaskRepository.cs:44-49`（`ScanTasksAsync`，`database.From<rms_tasks>().Select()` 无 `Lock(NoLock)`）；`RCS.Domain.Kernel/Services/BusinessTaskService.cs:34-35`（一个 UoW 内）；`RCS.Domain.Kernel/Legacy/BusinessBridge.cs:233-252`（后台 `Task.Run` 中先 `ScanAsync` 再 `OpenControlsAsync`，每拍最多等 200ms）。
- 触发步骤：1) 桥接每 `ScanMs`（默认 1000ms）后台执行整表扫描；2) 同时 `FinishAsync`/`CancelledAsync` 在 Default 连接删除/更新 `rms_tasks` 后，仍在等 Wms 的 `UpdateRemark`/`CancelTask`（最长 30 秒，见 §1.3）；3) 扫描的 SELECT 在没有 NOLOCK、RCSI 关闭的库上碰到该未提交 X 锁，等待；4) 扫描任务中的 `_scan` 不完成，`ApplyAsync` 不执行，新单入池、900/600 处理全部冻结在上一次结果；5) 反向地，扫描已读到的行在 READ COMMITTED 下持有 S 锁，同一时段的写可能等扫描语句结束。
- 证据：本轮只读查库 `is_read_committed_snapshot_on=False`；代码里唯一显式 NoLock 的是 `RowAsync`（`:52`）、`GetOpenControlsAsync`（`:178-181`）、`ArchiveRmsTask`（`RMSTaskHisRepository.cs:26、36`）等，`ScanTasksAsync` 是明显的例外。`BusinessTaskService` 未设置命令超时，`MssqlDapperContext` 默认交给 SqlCommand（30s）。`BusinessBridge.ScanAsync` 的 `Task.WhenAny(scan, Task.Delay(WriteWait))` 只等 200ms 就返回（`:242`），旧 `_rows` 继续使用。
- 后果：一张单的 WMS 慢写就能让整轮业务扫描等几十秒；期间不能发现新业务单、不能处理取消/改车，现场表现为“新单不进、取消不生效”，直到扫描恢复。严重度取决于 `rms_tasks` 实际规模和 WMS 响应；本机快照只有 1 行，表大时更明显。不会丢数据，但会造成明显延迟/卡单，属于中。
- 反查：读 `ScanTasksAsync` 的结果在 `ApplyAsync`（`BusinessBridge.cs:254-281`）里只用于提示和条件写：`UpdateProgressIfChangedAsync` 的 UPDATE 带 `status < 600` 条件（`BusinessTaskRepository.cs:74-80`）、`TryBindJobAsync` 带 `job_id IS NULL` 条件（`:58-61`）、`TryMarkStartedAsync` 带 `start_time IS NULL`（`:90-93`），加 NOLOCK 的脏读风险有限；本轮改动的同类只读路径（`RowAsync`:52、`GetOpenControlsAsync`:178-181、`ArchiveRmsTask` `RMSTaskHisRepository.cs:26、36`）已经用了 NoLock，`ScanTasksAsync` 是例外。`ScanAsync` 在后台跑，不阻塞内核 Pump 线程（这是它的设计目的），但 `_scan` 不结束就不开下一轮扫描。
- 建议：给 `ScanTasksAsync` 加 `Lock(Lock.NoLock)`（或在受控快照/读副本上读）；更治本的是缩短 `FinishAsync`/`CancelledAsync` 持有默认库行锁的时间（把 WMS 写移出本地事务或改用 Outbox）；如现场允许，评估开启 `READ_COMMITTED_SNAPSHOT`。同时给扫描加“结果是否覆盖写入条件”的单元测试。
- 复现/状态：数据库设置与代码均已核实；未做写库压测，现场表规模/WMS 延迟下的实际卡顿待确认。

### A06-6【中】WMS 终态写入缺状态守卫：`VehicleCompleteTask` 会把已取消(900)改回 12；`CancelTask`/`CompleteTask`、`DeleteIO` 也有同类问题（可能与主审笔记重复：A06-3）

- 位置：`RCS.Infrastructure.Interface/Wms/IntermediateDbClient.cs:592-599`（`VehicleExecuteTask` 有 `<900`）、`:610-616`（`VehicleCompleteTask` 只有 `CONTROL_ID`）、`:632-642`（`CancelTask` 无条件写 900）、`:647-657`（`CompleteTask` 无条件写 999）、`:577-590`（`DeleteIO` 对已 `>=900` 的行直接删、不归档）、`:854-895`（`ArchiveTask` 删插历史）。
- 触发步骤：1) WMS 控制单被写成 900（可能来自旧作业/人工/其它入口；用户规则是 WMS 不能取消，但 `VehicleCompleteTask` 作为公共接口仍应自保）；2) 内核仍有一个“放货（VehicleComplete）”回告在途或重试（`BusinessBridge.FinishDropoffAsync` 的 `DroppedAsync` 在行/作业仍存在时重试；或旧实例/另一个写者的迟到回告）；3) `VehicleCompleteTask` 的 UPDATE 不带状态条件，把 900 改成 12；4) 后续 `CancelTask`/`CompleteTask` 也可能把 999 改回 900 或反之，并把 `CONTROL_END_TIME` 重写；5) `DeleteIO` 遇到已经是 900/999 的行不补归档直接删除。
- 证据：`VehicleExecuteTask` 的注释和 `WHERE CONTROL_STATUS < 900` 表明“终态不能改回执行中”是已知规则；`VehicleCompleteTask` 没有同类条件。`CancelTask`/`CompleteTask` 的 UPDATE 都只有 `CONTROL_ID`。`ArchiveTask` 以 `CONTROL_ID` 删历史再插入（`:866-893`），所以重复归档只留一行，但状态/结束时间以最后一次调用为准。WMS 事件处理器只 `Notify` 异常，不校验影响行数。
- 后果：已取消/已完成的控制单可被迟到或重复的“车辆完成/取消/完成”覆盖成错误终态，WMS 与 WCS 的状态、结束时间、历史表不一致；`DeleteIO` 在异常写入 900/999 的情况下会丢历史。当前内核自身同一张单的 `Dropped`/`Cancel`/`Finish` 走 `WriteAsync` 单队列（`BusinessBridge.cs:153-184`）不会并发，但外部 900 写入、旧 Hangfire/旧实例、更新后的 `StartedAsync` 以外的路径无法由这把队列保证；用户规则“WMS 不能取消”降低了现场触发的概率，不能替代接口自保。
- 反查：`VehicleExecuteTask` 已有 `<900` 守卫，说明同类接口的写法是有的；`Started` 的晚到 11 被 `<900` 挡住，反过来 12 却没被 `VehicleComplete` 的 `<900` 挡住（`12<900`）。`tests/WmsApi.Tests` 的假实现只按方法名记录调用，不模拟 900/999 当前状态，因此无法发现这种覆盖。`DeleteIO` 的调用方（`WcsReportStatus`、`SharedService.CancelTask`）多不以“先补归档”为前提。
- 建议：所有终态写入都加当前状态条件并检查影响行数：`VehicleExecuteTask` 用 `<12`（或仅允许 0/7/10/11），`VehicleCompleteTask` 用 `IN (0,7,10,11)`，`CancelTask`/`CompleteTask` 按允许的来源状态限制；影响 0 行时告警而不是静默成功。`DeleteIO` 在删除前若 `>=900` 且历史无该 `CONTROL_ID`，先补一次 `ArchiveTask`。补“终态不可覆盖”的单元测试。
- 复现/状态：缺条件已由代码证明；900 与在途 `VehicleComplete` 的实际并发依赖外部写入/旧实例，未复现，现场可达性待确认。

### A06-7【低】`VehicleExecuteTask` 的 `<900` 会把已 12 的控制单改回 11（主审笔记的待确认项，本轮确认路径）

- 位置：`RCS.Infrastructure.Interface/Wms/IntermediateDbClient.cs:592-599`（`CONTROL_STATUS < 900`）；`RCS.Domain.Kernel/Services/BusinessTaskService.cs:47-58`（`start_time` 判定）；`RCS.Domain.Kernel/Legacy/BusinessBridge.cs:650`（重启后 Segment 2 都会 `ReportStart`）、`:261`（行没了才清 `_starts`）；`RCS.Infrastructure.Repository/BusinessTaskRepository.cs:98-136`（放货写货位/条码）。
- 触发步骤：1) 作业在开始时 WMS 回告持续失败（因此 `rms_tasks.start_time` 仍为 NULL）；2) 照常取货；3) 放货时 WMS 已恢复，`DroppedAsync` 把 `IO_CONTROL` 写成 12；4) 在随后 `FinishAsync` 删除 `rms_tasks` 之前进程退出/被重启；5) 重启后作业仍是 `PickedUp`/Segment 2、业务行还在、`start_time` 为 NULL；6) `FollowAsync` 走 `j.Segment == 2` 分支再次 `ReportStart`，`StartedAsync` 不自知 12 已写，调用 `VehicleExecuteTask`；7) `CONTROL_STATUS < 900` 对 12 成立，写成 11。
- 证据：`VehicleExecuteTask` 的注释只防“900 起”，`12` 小于 900；`StartedAsync` 的幂等只由本地 `start_time` 承担，而 12 的写入不检查/不记录 `start_time`；`StopStart` 只在进程内生效，重启后 `_starts` 为空。重启后的 `ReportStart` 条件 `j.Status == Dispatched || j.Segment == 2 || _starts.ContainsKey`（`:650`）覆盖了 Segment 2。
- 后果：WMS 控制单在放货完成后退回“执行中(11)”，如果后续恢复没能再次放货/收尾，会一直停在 11；WMS 下游可能因此认为车辆尚未完成。属于低概率（需开始回告失败 + 放货后收尾前重启）的状态回退，不丢货，但账对不上。
- 反查：若 `start_time` 已写（开始回告成功）则 `StartedAsync` 在第 50 行直接返回，不会发生；写入阶段失败会回滚 `start_time`，只有“开始一直失败”+“收尾前重启”才满足。`VehicleCompleteTask` 没有把 12 标成“已开始”的记录；`FinishAsync` 没有机会回补 `start_time`。测试 `PickupTests.cs:1253-1265` 只测“送途中重启后继续回告”，没测“已放货后重启”的回归。
- 建议：`VehicleExecuteTask` 改为只允许 `<12` 的前置状态（如 0/7/10），不要覆盖 12；或在 `DroppedAsync`/放货写入时顺带补记一个“已回告过开始”（即使实际没收到）并让重启不再发 11。更稳的是把开始回告做成独立 Outbox，按时间顺序发送并在 12 后自动丢弃。
- 复现/状态：代码路径成立；触发条件为多个低概率事件叠加，未复现。

### A06-8【低】`WriteAsync` 观察上一步失败时若步骤不同不会 `await`，异常被静默；任务号复用后的旧内存标记不可复用（D03 待确认 5 已记）

- 位置：`RCS.Domain.Kernel/Legacy/BusinessBridge.cs:153-184`（`:176-180`：`w.Now = null` 后，`if (now.Step != step) continue;` 不会 `await now.Task`）、`:187`（`Written`）、`:920-926`（`Forget` 不清 `_writes`/`_serviceDone`/`_svc`/`_retryAt`）。
- 触发步骤：1) 某张单的一个 `WriteAsync(keep:true)` 写任务在 200ms 内未完成，`WriteAsync` 返回 false（`:169-175`）；2) 同一拍或下一拍，另一个步骤（如“备注”）对同一 order 调用 `WriteAsync`，前一个任务此时已经失败；3) `w.Now` 被清空，代码因 `now.Step != step` 直接 `continue`，旧的 faulted Task 没有被 `await`；4) 发起该步骤的上层调用此前已返回 false，只能靠下一拍按业务状态重试；若该步骤此后不再被调用（例如单子被取消/删除），错误只留在后台 Task。
- 证据：`continue` 分支前没有 `await now.Task` 或 `try/catch`；`WriteAsync` 只在 `now.Step == step` 分支 `await`（`:180`）。`Forget` 只清 `_rows/_starts/_byJob/_failed`（`:920-926`），同文件 `_serviceDone`（`:54`）、`_svc`（`:52`）、`_retryAt`（`:53`）、`_writes`（`:139`）不在清理范围。
- 后果：失败日志可能缺失，现场只看到“下一轮重试”或最终超时，排查困难；一般不会造成数据丢失（上层按业务状态会重试 keep 步骤）。关于任务号复用：本轮反查发现 `PersistentJobStore.InsertAsync` 在旧作业已结束/已归档时会把新作业的 `ClaimVersion` 接续为旧值（`PersistentJobStore.cs:145-153`），新作业首次认领后版本比旧作业大；`ServiceKey`/步骤名都带 `ClaimVersion`（`BusinessBridge.cs:681、712、714、728、730`），所以**正常任务号复用不会撞上旧 `_serviceDone`/`_writes.Done`**；只有 live `kernel_job` 和 `kernel_job_his` 都被清理（`HistoryKeepDays` 到期）而进程仍保留旧内存键时才会撞，概率极低。`_writes`/`_serviceDone` 的长期残留仍属内存只增不减的隐患。
- 反查：`D03-3` 报告第 4 条待确认已提同类；`D03` 第 5 条待确认已提 `continue` 不 await。本轮确认其代码依据和正常复用不撞的结论，建议至少加日志/在 `Forget` 中清理这些键；不要为了“省一次写”保留跨单据的无版本标记。
- 建议：在 `continue` 前统一 `await now.Task` 并捕获/记录；`Forget` 时清 `_serviceDone` 中该 jobId 的所有 `#` 前缀键、`_svc`/`_retryAt` 同前缀键；若担心清理影响在途操作，可按 `jobId#` 前缀清理已完成/已取消单的键。
- 复现/状态：`continue` 不 await 的路径由代码证明；`_serviceDone` 跨复用撞车经 `ClaimVersion` 接续反查后认为正常路径不成立，仅保留为待确认（见下）。

## 待确认

1. **`_serviceDone`/`_writes`/`_svc` 在取消/异常结束时未清理，是否会在作业历史被彻底清掉后影响同号新任务**：`BusinessBridge.cs:54、139、920-926`；`PersistentJobStore.cs:145-153` 会在旧作业结束/归档时接续 `ClaimVersion`，新任务首次认领后版本更大，步骤名/服务键不会与旧单相撞。只有 `kernel_job` 与 `kernel_job_his` 都被清理（超过 `HistoryKeepDays`）且进程内仍留旧键时，新任务会从 1 重新计版本，才可能命中旧 `_serviceDone`/`_writes.Done`。验证：把作业历史清到同号任务无记录，进程不重启，再复用任务号；或直接构造旧内存键验证。当前未复现。
2. **`VehicleCompleteTask` 的时间窗口在现有现场规则下是否可达**：用户规则是 WMS 不能取消，内核自身的 `Cancel`/`Finish`/`Dropped` 通过 `WriteAsync` 单队列串行；需要确认是否存在外部/旧作业/旧实例写 900 的路径，或写权接管期间两个 bridge 同时写 WMS 的窗口（与 A16/D03-2 写权交接一起看）。未用真库验证。
3. **`ScanTasksAsync` 在实际 `rms_tasks` 规模下的等待时长**：本机快照 `rms_tasks` 1 行，不能代表现场；需在现场只读查表行数/执行计划，并观察 WMS 慢时桥接扫描日志是否超过 30s。按只读规矩未压测。
4. **`StartedAsync` 的“开始执行”被放弃后 `start_time` 缺失**：`StopStart` 在放货前把 `Done=true` 后不再重试（`BusinessBridge.cs:220-225`），若开始一直失败，`start_time` 永远为空；是否允许这种“开始回告缺失但已放货”的最终状态，需要业务确认；它也是 A06-7 的前提。代码上成立，现场是否接受待确认。

## 跨范围线索（交给其它对话）

- **D03-1 已提**：`DroppedAsync`/`FinishAsync`/`CancelledAsync` 在本地事务内调 WMS/WCS、`ScanTasksAsync` 无 NoLock。本报告 A06-1~A06-5 补充了提交顺序、半写窗口、锁顺序与 RCSI 关闭下的具体后果；合并时建议把 D03-1 与 A06-1/A06-2/A06-3/A06-4/A06-5 放在一起看。
- **A09**：`ChangeEndAsync` 的 WMS 失败会把作业终点回退（`BusinessBridge.cs:406-424`）；`CancelledAsync` 与 `_ends` 的重启窗口也属 A09。A06 只补了“同库双连接导致终点本地已提交、WMS 未提交”的提交顺序证据。
- **A01/A16/D03-2**：写权接管时旧实例的 `BusinessBridge` 是否仍会写 WMS（没有 `WriterFence` 检查），会放大 A06-6/A06-7 的终态覆盖与重复写；与启动写权交接一起查。
- **A05**：`IO_CONTROL`/`IO_CONTROL_HIS` 的归档由 WMS 侧 `ArchiveTask` 完成；`DeleteIO` 对 `>=900` 行不补归档（A06-6）与归档/清理专题交叉。
- **A11/D02**：NoLock 使用规则、`CommandTimeout` 默认 30s、`Moved`/`DateTime.Now` 混用（`CancelTask`/`CompleteTask`/`ArchiveTask` 的 `CONTROL_END_TIME = DateTime.Now` 与 `IO_CONTROL_HIS` 的文本时间）建议由 A11/D02 统一结论。
- **A14/A16**：`BusinessBridge` 的新 `ReportStart`/`WriteAsync` 并发与失败路径没有测试；建议补“开始回告在途时取消”“提交失败注入”“任务号复用（取消中途）”“扫描被长事务挡住”四类测试。
