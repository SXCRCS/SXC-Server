# D04 仓储与SQL正确性专项

- 审查范围：`RCS.Infrastructure.Repository` 全部仓储、`RCS.Infrastructure.Interface/Wms/IntermediateDbClient.cs`、`RCS.Application.Query` 中直接操作这些表的查询、`RCS.Infrastructure.Database/Seedwork` 的 SQL 生成规则（只看仓储如何使用）。重点看当前代码，不只看 diff；未改任何源码、配置、测试或数据库。
- 实际看过的主要文件 / diff：`BusinessTaskRepository.cs`、`KernelJobRepository.cs`、`KernelRuntimeRepository.cs`、`KernelAuditRepository.cs`、`KernelProjectionRepository.cs`、`DeviceTaskRepository.cs`、`InstructionRepository.cs`、`CellCommonRepository.cs`、`DeviceRepository.cs`、`RMSTaskRepository.cs`、`RMSTaskHisRepository.cs`、`RmsInstructionsRepository.cs`、`FlowHistoryRepository.cs`、`RmsvehiclesRepository.cs`、`SiteMapRepository.cs`、`SimulationResetStore.cs`、`SessionRepository.cs`、`WcsDevieRepository.cs`、`InterfaceRepository.cs`、`KernelUserOpRepository.cs`；`IntermediateDbClient.cs`；`BusinessFlowReadModel.cs`、`KernelDeviceTaskQuery.cs`、`KernelQueryService.cs`、`QueryHelper.cs`；`MssqlDapperSchema.cs`（`Add`/`BuildInsert`/`BuildSelect`/`BuildUpdate`/`Lock` 映射）；未提交 diff：`git diff -- RCS.Infrastructure.Repository RCS.Infrastructure.Interface/Wms RCS.Infrastructure.Database/Seedwork/MssqlDapperContext.cs`；实际库结构快照 `_实际库结构-20261226.md`，并对索引、行数、重复值做了只读 SELECT 核对。
- 结论摘要：共 9 条（中 3、低 6），未发现确定为高的问题。没有发现可注入路径：仓储里的原始 SQL 只有 `SimulationResetStore`（表名固定、值走参数），其余 SQL 由表达式树生成，闭包值参数化，内核仓储没有把外部字符串传给 `Where(string)`/`OrderBy(string)`；内核各 `IN` 列表都有 1000 分块或小上限，未发现 2100 参数溢出。最需要先处理的是两条：`InsertAMTask` 在 `Add` 前写的 `Where` 根本不进 SQL（同一 WMS 控制号重推会重复建控制单），以及归档/清历史在两张没有时间索引的表上按时间取批（积压后每批全表扫，可能越清越慢）。三条中等问题详见下。
- 只读声明：本轮只读了代码和索引/行数目录，执行过 `sys.indexes`、`sys.partitions`、`COUNT(*)` 和 `GROUP BY` 只读查询，没有写入、DDL、锁表或启动程序。以下“实测”均指只读查询结果。

## 问题

### D04-1【中】`InsertAMTask` 在 `Add` 前写的 `Where` 条件不进入 SQL，同一 `MANAGE_ID` 重复推送会重复建控制单

- 位置：`RCS.Infrastructure.Interface/Wms/IntermediateDbClient.cs:753-779`（条件在 758 行、`Add` 在 759 行）；`RCS.Infrastructure.Database/Seedwork/MssqlDapperSchema.cs:62-97`（`BuildInsert` 只拼列和值）、`:198-214`（`Add` 直接执行 `BuildInsert`，完全不使用 `_where`）。
- 触发步骤：1) WMS 用同一个 `taskId`（写入 `IO_CONTROL.MANAGE_ID`）发两次 `CreateTask`，例如请求超时后重发；2) `RCS.Domain.Interface/EventHandlers/(e.g.)SyncInputExecutingEventHandler_CreateTask.cs:36-41` 每次都会调用 `InsertAMTask`；3) 两次都执行 `INSERT INTO IO_CONTROL (...)`，`Where(c=>c.MANAGE_ID != MANAGE_ID || c.MANAGE_ID =="0")` 从未出现在最终 SQL 中。
- 证据：`MssqlDapperSchema.Add` 只调用 `BuildInsert()`，而 `BuildInsert` 不引用 `_where`；`Where` 设的条件只在 `BuildSelect/BuildUpdate/BuildDelete` 里使用。快照显示 `IO_CONTROL.MANAGE_ID` 没有唯一约束（只有非唯一 `IX_MANAGEID_STATUS`）。同一个控制单被 `GetTasks()`（`IntermediateDbClient.cs:54-58`）按 `CONTROL_STATUS == 0 && PRE_CONTROL_STATUS == 0` 两次读出；`AutoGenerateCommandHandler` 会为每行生成指令组，`AutoGetManageTaskCommandHandler` 再为每个 `T_DEVICE_TASK` 组插入 `rms_tasks`，而 `rms_tasks.Task_no` 也没有唯一约束。
- 后果：同一 WMS 单据会在 `IO_CONTROL` 出现两行、随后多出第二个 `T_DEVICE_TASK` 指令组和同号 `rms_tasks` 行。内核作业号固定为 `RMS-{Task_no}`，桥接按 `Task_no` 把多行收成一行，因此不一定变成两次搬运，但会留下重复的控制单/业务行和重复的历史归档，取消/改车/改终点时 `RowAsync` 又只取其中一行（见“待确认”），现场需要人工清理。若旧路径仍对第二个指令组执行，就会重复取放。
- 反查：`IO_CONTROL` 没有 `MANAGE_ID` 唯一索引；`GetTasks` 没有按 `MANAGE_ID` 去重；CreateTask 入口没有幂等检查；`InsertAMTask` 没有先查存在再插。只读核对当前库：`IO_CONTROL` 1461 行中 `CONTROL_STATUS=11` 仅 3 行、`900` 64 行、`999` 1394 行，说明该表长期保留已完成行，不会自动把重复行清掉。
- 建议：把“存在就不插”写成真正的 SQL 条件（`INSERT ... SELECT ... WHERE NOT EXISTS`，或先在同一事务里按 `MANAGE_ID` 锁定查询再插），并给 `IO_CONTROL.MANAGE_ID` 加唯一约束/过滤唯一索引（注意 `MANAGE_ID='0'` 的占位行）；`InsertAMTask` 的返回值和插入行数要按实际影响行数判断；补一条 WMS 重发同一 `taskId` 的测试。
- 复现/状态：已由代码证明（`Where` 在 `Add` 前不生效）；重复触发依赖 WMS 是否重发，未在真库用写操作复现。

### D04-2【中】归档取批在 `kernel_audit` / `outbox_msg` 上按未建索引的时间列过滤，积压后每批全表扫，且归档命令用默认 30 秒超时

- 位置：`RCS.Infrastructure.Repository/KernelAuditRepository.cs:56-69`（`kernel_audit` 按 `site_id + at_utc < before` 取批，无 `OrderBy`、无锁提示）；`RCS.Infrastructure.Repository/KernelJobRepository.cs:132-145`（`outbox_msg` 按 `site_id + created_at_utc < before` 取批）；`RCS.Domain.Kernel/CommandHandlers/ArchiveKernelRecordCommandHandler.cs:27-33`（一个事务里依次归档审计、出箱、作业；没有调用 `SetCommandTimeout`）。
- 触发步骤：1) 内核产生审计/出箱的速度超过归档上限（`KernelService.ArchiveFinished` 对 `ArchiveKernelRecord` 一次最多 20 轮、每轮 200 条，见 `RCS.Application.Command/Implements/KernelService.cs:54-59`），或某轮归档因锁等待/异常失败；2) `kernel_audit` 或 `outbox_msg` 积压；3) 每一批都必须先把整个实时表按时间列扫一遍才能取到 200 行。
- 证据：只读查 `sys.indexes` 得到：`kernel_audit` 只有 `PK_kernel_audit(audit_id)` 和 `UQ_kernel_audit_op_kind(site_id,operation_id,kind)`；`outbox_msg` 只有 `PK_outbox_msg(outbox_id)`、`IX_outbox_msg_aggregate(site_id,aggregate_type,aggregate_id)`、`IX_outbox_msg_pending(site_id,published_at_utc,next_retry_utc)`。两表都没有 `at_utc` / `created_at_utc` 索引。`ArchiveKernelRecordCommandHandler` 没有设置命令超时；`AbstractDatabase.CommandTimeout` 默认 `null`，即 Microsoft.Data.SqlClient 默认 30 秒。作为对照，`DeleteKernelRecordCommandHandler.cs:26-38` 对没有时间索引的历史清理单独设了 300 秒。
- 后果：正常时实时表只保留约 1 分钟数据，问题不明显；一旦积压，每批扫描成本随表增长，归档会越来越慢；单条 SQL 超过 30 秒后命令回滚，下一次还是同样的扫描，积压继续放大。审计/出箱表变大后，`FlowHistory` 和监控页读取也随之变慢。这一条与主审 A05 记的“归档窗口可能被最早 200 张卡住”是不同环节（本条是取批索引/超时），两者会互相放大。
- 反查：当前实测行数 `kernel_audit` 36、`outbox_msg` 6，尚未触发；`kernel_job_his` 和 `kernel_audit_his` 都有时间索引，实时表没有；`Outbox` 写入只增不改，适合按 `created_at_utc` 建索引；`kernel_audit` 的写入路径 `AuditExistsForUpdateAsync` 用的是 `(site_id,operation_id,kind)` 唯一索引，不受新增时间索引影响。
- 建议：加 `IX_kernel_audit_site_at (site_id, at_utc)`（或按 `at_utc` 聚集/包含必要列）和 `IX_outbox_msg_site_created (site_id, created_at_utc)`；取批加 `OrderBy(at_utc)`/`OrderBy(created_at_utc)` 让范围可控；`ArchiveKernelRecordCommandHandler` 显式设超时并逐表返回计数（不要用 `Math.Max` 掩盖某张表已经饿死）；对积压量打点告警。
- 复现/状态：索引缺失已由只读索引目录证明；性能/超时后果未压测，属于静态证明的性能风险。

### D04-3【中】清历史对 `outbox_msg_his` / `move_request_his` 按无索引的 `updated_at_utc` 取批，每批全表扫，90 天历史可能清不完（与主审 A05 清历史笔记重叠）

- 位置：`RCS.Infrastructure.Repository/KernelRuntimeRepository.cs:265-298`（`Outbox` 用 `outbox_msg_his.updated_at_utc < before`，`MoveRequest` 用 `move_request_his.updated_at_utc < before`，`Lock.NoLock`、`Take(batch)`、无 `OrderBy`）；`RCS.Domain.Kernel/CommandHandlers/DeleteKernelRecordCommandHandler.cs:20-44`（每批 1000，历史表 SQL 限时 300 秒）；`RCS.Application.Command/Implements/KernelService.cs:72-85`（每张表最多 1000 批，某张表没删完就直接停止后面表）。
- 触发步骤：1) `HistoryKeepDays=90` 到期后第一次清理，或某天清理没跑/换小保留天数；2) 历史表积压；3) 每批先按 `site_id` 找到该场地的全部历史行再按 `updated_at_utc` 过滤，最后按主键删。表越大，每批扫描越大；删掉的行越少，需要的批数越多。
- 证据：只读查 `sys.indexes`：`move_request_his` 只有 `PK(site_id,request_id)`、`IX_move_request_his_job(job_id,claim_version)`、`IX_move_request_his_route(current_route_id)`；`outbox_msg_his` 只有 `PK(outbox_id)`、`IX_outbox_msg_his_seq(site_id,seq)`（聚集）、`IX_outbox_msg_his_aggregate(site_id,aggregate_type,aggregate_id)`。两表都没有 `updated_at_utc` 索引。当前实测 `move_request_his` 2770 行、`outbox_msg_his` 6360 行；按内核每分钟产生作业消息和每张单多条行走请求的速度，90 天后会是百万级到千万级。其余三张历史表 `kernel_audit_his(site_id,at_utc)`、`kernel_job_his(site_id,updated_at_utc)`、`device_task_his(created_at_utc)` 有时间索引；主审 A05 笔记里“五张表都没有时间索引”与实际不符（实际是五张中三张有、两张没有，见上）。
- 后果：清理第一张 `Audit` 表遇积压时，后面的表可能永远轮不到（`DeleteHistory` 在上一张表未删完时直接 return）；即使轮到，单批全表扫可能超过 300 秒而回滚，清历史永远追不上，历史表继续膨胀，备份、页面查询变慢；`NoLock` 让它在读上不挡内核，但会吃 IO/CPU。该结论与 A05 主审“清历史一次没在真库跑过”的验证缺口一致，本条补充的是两张表缺索引的确定证据。
- 反查：`outbox_msg_his` 的列与 `outbox_msg` 一致，`updated_at_utc` 在归档时写入且之后不变；`move_request_his` 同理；没有别的清理程序。当前 `DeviceTaskArchiveJob` 每分钟把实时行迁入历史，历史只增不减，直到清历史成功。
- 建议：加 `(site_id, updated_at_utc)` 索引（`move_request_his` 可考虑 `(site_id, submitted_at_utc)` 或按 `updated_at_utc`），与实时表同列命名保持可读；取批按索引列排序；把清理各表的进度/删除数写日志，避免某张表“没删完但静默返回”；首次启用或保留天数变更时先做一次小规模清理验证。
- 复现/状态：索引缺失已由只读查询证明；实际删除成本未压测。可能与 A05 的“清历史追得上吗”结论重复，但本条给出精确表名和索引目录证据。

### D04-4【低】`T_DEVICE_TASK` 组号无索引，内核提升机仍走无 `NOLOCK` 的 `GetInstructions` 整表扫（可能与 A10/A15 的索引清单重复）

- 位置：`RCS.Infrastructure.Repository/InstructionRepository.cs:27-53`（`GetInstructions` 按 `TASK_GROUP/TASK_ROUTE/TASK_STATUS/TASK_NUMBER` 走 `Where`，无锁提示）、`:83-91`（新加的 `GetGroup` 才用 `NoLock` 取主键再按主键读）；`RCS.Infrastructure.Connection/Kernel/LiftServiceProvider.cs:180`（`MarkAsync`）、`:193-194`（`FinishAsync`）、`:201`（`LoadOpenAsync`）仍调用 `GetInstructions`。
- 触发步骤：1) 内核换层过程中 `VehicleExecutor.Lift.cs:212/316` 调用 `MarkAsync/FinishAsync`；同时另一台车的换层或 WMS 指令在写 `T_DEVICE_TASK`；2) `GetInstructions((Task, group))` 对全表做扫描并逐行加共享锁；3) 碰到被另一个事务更新的行就等待；`LoadOpenAsync` 还会把全表读进内存再按 `LiftChangeRows.Is` 过滤。
- 证据：快照/只读索引显示 `T_DEVICE_TASK` 只有 `PK__T_DEVICE__... (TASK_ID)`，没有 `TASK_GROUP` 或 `TASK_ROUTE` 索引；同一文件的 `GetGroup` 注释明确写了“表上没有组号的索引，直接查会整表扫，碰到别的单被锁住的行就得等”，但提升机路径未改用 `GetGroup`。`VehicleExecutor.Lift.cs` 的 `MarkStep` 是后台任务，`MarkSentAsync` 在发完取车/送车后 await，`LoadOpenAsync` 在重启恢复和 `PumpLiftResume` 中 await。
- 后果：换层指令的台账状态写入可能被别的 `T_DEVICE_TASK` 读者/写者拖慢，最坏按事务超时；重启恢复时全表读取旧指令行，恢复变慢。当前 `T_DEVICE_TASK` 只有 1 行，现场数据量小，故列低；但只要指令表保留历史/并发增多，这是确定的整表扫描和锁等待点。
- 反查：`GetGroup` 的修复只覆盖业务任务完成/取消路径，提升机路径未覆盖；`LoadOpenAsync` 不能用按车号过滤，因为表上没有车号索引，属于同一根因。
- 建议：给 `T_DEVICE_TASK` 加 `(TASK_GROUP, TASK_ORDER, TASK_ID)` 索引；提升机的 `MarkAsync/FinishAsync` 改用 `GetGroup`（它已经按主键逐条读并避免锁等待）；`LoadOpenAsync` 可按指令类型过滤并加上时间/状态条件，或至少加 `NoLock` 并限制读取窗口。
- 复现/状态：锁和扫描方式由代码和索引目录证明；实际换层并发等待未压测。

### D04-5【低】`UpdateCellStatusandRunStatus` 计算了 `run_status` 却不写，取放货只更新 `cell_status`

- 位置：`RCS.Infrastructure.Repository/CellCommonRepository.cs:179-189`；调用方 `RCS.Infrastructure.Repository/BusinessTaskRepository.cs:113`（取货）和 `:131`（放货）。
- 触发步骤：1) 内核取货/放货完成，调用 `UpdateCellsForPickupAsync/UpdateCellsForDropoffAsync`；2) 内部调 `UpdateCellStatusandRunStatus(cell, cell_status, "0")`；3) 方法计算 `intrun_status = Convert.ToInt32(run_status)` 后没有使用，`Update` 只带 `{ cell_status = intcell_status }`。
- 证据：方法签名和注释写的是“修改 cell_status 和 run_status”，参数也传了，但更新语句只写 `cell_status`；条件 `cell_status != intcell_status` 也不包含 `run_status`。只读查 `WCS_CELL`：`cell_code` 无重复（当前 0 个重复），`cell_code_wms` 有 48 组重复（最大一组 11 行）；但解决方案内 C# 代码只读 `run_status_rms`（`RCS.Application.Query/AutoMapper.cs:173` 等），`run_status` 只出现在实体和此方法。
- 后果：`WCS_CELL.run_status`（注释为“wcs运行状态：0-空闲，1-锁定/运行”）不随取放变化；如果有旧界面/WMS 或外部报表读这一列，会看到过期的运行状态。当前代码里找不到它的读者，因此实际影响待确认，列低。
- 反查：`UpdateCellStatusandRunStatus` 只在 `BusinessTaskRepository` 两处被调用；`CellCommonRepository` 的 `run_status_rms` 更新走另一个方法；`V_WCS_CELL` 实体只有 `run_status_rms`。所以如果旧系统不直连 `WCS_CELL.run_status`，这就是死参数/死字段。
- 建议：把 `run_status` 加进 `Update` 并纳入变化条件，或者删掉参数、把方法名/注释改成只更新 `cell_status`；在确认 WMS/前端是否读该列后再定。
- 复现/状态：代码已证明参数被忽略；是否有人读 `run_status` 待确认。

### D04-6【低】`GetCrossTask` 的 `CONTROL_TASK_TYPE` 同时等于 99 和 5，SQL 条件恒假，永远返回 0

- 位置：`RCS.Infrastructure.Interface/Wms/IntermediateDbClient.cs:479-487`（`Where(c => c.CONTROL_TASK_TYPE == 99 && c.CONTROL_TASK_TYPE == 5 && c.CONTROL_REMARK != vehical)`）；入口 `RCS.Domain.Interface/EventHandlers/SyncOutputExecutingEventHandler_Wms_Cross.cs:28`。
- 触发步骤：WMS 调用 `Wms_Cross` 计数接口；实现从 `IO_CONTROL` 取 `CONTROL_TASK_TYPE` 同时等于 99 和 5 的行，任何行都不满足。
- 证据：一个列不可能同时等于两个不同的常量；同文件 `GetChangeLayerTask` 的条件是 `CONTROL_TASK_TYPE == 5 && status<900 && status>0`，看起来这里 `99` 与 `5` 是历史改版残留。该查询没有 `NoLock`，并且是 `Select()` 全列后再 `Count()`，但条件恒假，实际不会返回行。
- 后果：接口永远返回 0；如果 WMS 依赖这个数做跨层/换层统计，会得到错误的 0。当前没有证据表明它影响内核派车。
- 反查：没有任何代码将 `CONTROL_TASK_TYPE` 同时写为 99 和 5；`GetCrossTask` 的调用方只经过 WMS 接口事件。
- 建议：确认“Cross”的原意（任务类型 99 还是 5、是否排除当前车），改成正确条件并加一条有数据的测试；若是废弃接口则删除。
- 复现/状态：SQL 条件恒假，代码证明；实际业务影响待确认。

### D04-7【低】`InsertAlarmAsync` 用 `NOLOCK` 取该车第一条在用任务行，重复/未提交数据会把告警挂到错误任务号和条码

- 位置：`RCS.Infrastructure.Repository/KernelAuditRepository.cs:72-86`（`From<rms_tasks>().Lock(Lock.NoLock).Where(t => t.Rms_Id == rms && t.status > 0 && t.status < 600).Select().FirstOrDefault()`）。
- 触发步骤：1) 内核写告警；2) 同一车在 `rms_tasks` 中存在多条 `status` 在 1~599 的行（如重复 `Task_no` 或旧路径残留），或某行正在被另一个事务修改/回滚；3) 无 `ORDER BY` 的 `FirstOrDefault` 取任意一行，`NOLOCK` 可能看到未提交的值。
- 证据：`rms_tasks` 的 `Rms_Id` 没有索引，查询会扫表；`FirstOrDefault` 之前没有排序，也没有 `TOP` 条件以外的限定；当前库 `rms_tasks` 只有 1 行，暂无触发条件。`DeviceTaskRepository.GetActiveJobIdAsync` 类似地按 `(claimed_by, active)` 取一行，也有同样问题（见跨范围线索）。
- 后果：告警记录上的 `task_no`/`barcode` 可能挂错单；只影响告警展示/排查，不影响调度决策。如果 `NOLOCK` 读到未提交任务号而该事务回滚，告警指向不存在的任务。
- 反查：告警写库后不会再更新任务关联；`vehicle_alarm` 无外键约束；查询没有 `OrderBy`。
- 建议：按业务需要只取“当前绑定到该车作业”的任务行，或按 `create_time` 取最新一行并加 `ORDER BY`；若只是展示，可改为不挂任务号；至少加 `NoLock` 说明并确认重复任务行的处理策略。
- 复现/状态：代码路径明确；当前数据量下不触发，属于低概率数据脏读。

### D04-8【低】`LoadRoute` / `UnlockDevice` 先读后写无锁，内核桥接并发完成、取消时可能丢路线负载或丢设备解锁

- 位置：`RCS.Infrastructure.Repository/DeviceRepository.cs:88-123`（`LockDevice`/`UnlockDevice`）、`:249-263`（`LoadRoute`）；调用方 `RCS.Infrastructure.Repository/BusinessTaskRepository.cs:165`（完成时 `LoadRoute(...,-1)`）、`:234`（取消时 `UnlockDevice`）、`:239`（取消时 `LoadRoute(...,-1)`）；桥接并发上限 `RCS.Domain.Kernel/Legacy/BusinessBridge.cs:138`（`_writers = new SemaphoreSlim(16,16)`）和 `:161-166`。
- 触发步骤：1) 两笔业务单同时在桥接线程写库；2) 两笔单的指令组里有同一台设备（`T_DEVICE_MAIN.DEVICE_ID`）或同一条路线（`T_DEVICE_ROUTE.ROUTE_ID`）；3) 两个事务都先 `SELECT` 旧值，再各自算新值写回，后提交的覆盖先提交的。
- 证据：`UnlockDevice` 读 `DEVICE_LOCK` 后在内存里 `Except`，再 `UPDATE` 整个字符串；`LoadRoute` 读 `ROUTE_LOAD` 后在内存里 `+ loading`，再 `UPDATE` 该列；两条语句之间没有 `UPDLOCK`/版本条件，也不是 `ROUTE_LOAD = ROUTE_LOAD + @delta`。`BusinessTaskRepository` 的这些调用都在桥接的每单写入任务里，可并发到 16 个；同一设备/路线可以出现在不同单的指令组中。旧调度在 Active 下的门控不改变这些调用仍会执行。
- 后果：`ROUTE_LOAD` 计数偏大/偏小、`DEVICE_LOCK` 残留已删指令号或丢解锁。当前 `ROUTE_LOAD` 只被旧路线规划按权重使用（`RCS.Domain.Device/Strategies/RouteStrategy_Dijkstra.cs:61,67`），`DEVICE_LOCK` 在本解决方案只发现读写和显示，内核调度本身不读这两个字段；影响主要落在旧表显示、旧路线权重（可能影响 WMS 单据路径生成），列低。
- 反查：`T_DEVICE_MAIN.DEVICE_LOCK` 没有版本列，`T_DEVICE_ROUTE.ROUTE_LOAD` 也没有；同文件其他更新（`UpdateRoute` 等）带条件，只有这两处是读改写；`DeviceTaskRepository` 的内核台账未受影响。
- 建议：把 `ROUTE_LOAD` 改成原子增减（`ROUTE_LOAD = CASE WHEN ROUTE_LOAD + @delta < 0 THEN 0 ELSE ROUTE_LOAD + @delta END`）或先 `UPDLOCK` 再读；`DEVICE_LOCK` 用事务内 `UPDLOCK`/行锁序列化，或把锁集合改为独立表；如果确认这些字段旧系统已不读，宜标注为旧桥接数据并停止维护。
- 复现/状态：读改写结构已由代码证明；丢更新需要同一设备/路线并发触发，未压测。

### D04-9【低】业务流水页每次刷新全量读取 `IO_CONTROL`（所有列）再在内存取前 N 条，表只会增长

- 位置：`RCS.Application.Query/Implements/BusinessFlowReadModel.cs:38-52`（`ReadRecentAsync` 执行 `wms.From<IO_CONTROL>().Lock(NoLock).Select()`，无 `WHERE`、无 `TOP`；随后 `Page(...limit)` 才截取）。
- 触发步骤：1) 监控/单据页刷新；2) 读取全部 `IO_CONTROL` 行和所有列（包括 `ERROR_TEXT`、`GOODS_BARCODE`、`CONTROL_TASK_LEVEL` 等大文本列）；3) 大部分行是已完成的 999 或已取消 900，与本次页面实际需要的行无关。
- 证据：只读查 `IO_CONTROL`：`CONTROL_STATUS` 分布为 11=3 行、900=64 行、999=1394 行，即 1461 行中约 99.8% 是已结束单；`ReadRecentAsync` 每次都读全表，且 `live.Count` 永远大于 `limit`，后续历史表查询反而不会执行。`IO_CONTROL` 没有自动清理机制在代码内找到（只有 WMS 事件主动 `DeleteIO`）。
- 后果：当前 1461 行只是几百 KB 级，影响小；随已完成单增长，监控页的 DB 读、网络传输和内存排序线性增加；`NOLOCK` 不阻塞写，但会占用 DB 资源。属于效率问题。
- 反查：`BusinessTaskRepository.GetOpenControlsAsync` 对同一张表已经用 `CONTROL_STATUS < 12` 过滤（`BusinessTaskRepository.cs:176-183`），说明按状态过滤是可行的；本查询没有沿用。`KernelQueryService` 的其它接口至少带 site/limit 条件。
- 建议：把状态/时间/`TOP` 条件下推到 SQL，或只读最近窗口（`CONTROL_END_TIME >= @since` 或 `CONTROL_STATUS < 900`）；已完成记录从历史表按需分页；给 `IO_CONTROL` 增加合理的完成时间清理策略。
- 复现/状态：代码已证明全表读取；实际页面耗时未压测。

## 高风险 SQL 清单

| 表 / SQL | 位置 | 观察 |
|---|---|---|
| `INSERT IO_CONTROL`（`InsertAMTask`） | `IntermediateDbClient.cs:757-779` | `Where` 在 `Add` 前不进入 SQL；无唯一键防重（D04-1） |
| `kernel_audit` 归档取批 | `KernelAuditRepository.cs:56-69` | `at_utc` 无索引；无 `OrderBy`；默认 30s 超时（D04-2） |
| `outbox_msg` 归档取批 | `KernelJobRepository.cs:132-145` | `created_at_utc` 无索引（D04-2） |
| `outbox_msg_his` 清理取批 | `KernelRuntimeRepository.cs:274-278` | `updated_at_utc` 无索引；1000 条一批、每表最多 1000 批（D04-3） |
| `move_request_his` 清理取批 | `KernelRuntimeRepository.cs:284-288` | `updated_at_utc` 无索引（D04-3） |
| `T_DEVICE_TASK` 按组号查 | `InstructionRepository.cs:27-53`、`LiftServiceProvider.cs:180,193,201` | 只有主键；`GetInstructions` 无 `NOLOCK`；组号无索引（D04-4） |
| `rms_tasks` 整表扫描 | `BusinessTaskRepository.cs:44-49` | 无 `NoLock`、无 `site/status` 过滤、全列；与主审 A06/A07 重叠，只列不重复立条 |
| `rms_tasks` 按业务键取一行 | `BusinessTaskRepository.cs:51-52` 及各条件更新 | `Task_no` 只有非唯一索引；`TOP 1` 无排序，重复时取任意一行（见待确认 1） |
| `WCS_CELL` 按 `cell_code` 更新 | `BusinessTaskRepository.cs:113,131`；`CellCommonRepository.cs:167-198` | `cell_code` 有非唯一索引；重复时批量更新，当前无重复（见待确认 2） |
| `rms_vehicles` / `WCS_CELL` 投影逐行更新 | `KernelProjectionRepository.cs:55-97,102-160,166-181` | 每个变更车 SELECT/UPDATE + 每个占用格 UPDATE，N+1 写放大；与 A05 的投影成本笔记重叠，只列不重复立条 |
| `IO_CONTROL` 全表 `Select()` | `BusinessFlowReadModel.cs:38-52` | 全表和全列，已完成行占 99.8%（D04-9） |
| `rms_instructions` 按业务键删除/更新 | `RmsInstructionsRepository.cs:245-260,300-349` 等 | `task_no`、`instructions_no_send`、`status` 有索引；按 `instructions_no_send` 更新会多条，属旧设备路径，未单列 |
| `SimulationResetStore` 原始 SQL | `SimulationResetStore.cs:73-111` | 固定表名/生成 schema 名插值，业务值参数化；`TABLOCKX`/`Serializable` 阻塞问题属 A15，未发现注入 |
| `rms_tasks_his` 按 `Task_id` 归档 | `RMSTaskHisRepository.cs:26-80` | 先 NoLock 读再删主键插入；`Task_no` 无唯一约束时的多行归档行为见待确认 1 |

## 待确认

1. **`rms_tasks.Task_no` 无唯一约束 + 新 `RowAsync` 只取任意一行**：`BusinessTaskRepository.cs:51-52` 的新查询用 `Task_no` 加 `NoLock` 取 `TOP 1`，后续 `TryBindJobAsync`、`TryMarkStartedAsync`、`UpdateRemarksAsync`、`ChangeEndAsync` 都按这行的 `Task_id` 更新；而 `RMSTaskRepository.DeleteRmsTask` 仍按 `Task_no` 找出全部主键后**全部删除**。如果 `Task_no` 有重复（旧路径 `AutoGetManageTaskCommandHandler` 插入 `rms_tasks` 与把 `T_DEVICE_TASK` 标 Running 不是同一原子操作，见主审 A07 笔记），新代码会随机处理其中一行、删除时却删全部，造成进度/绑定/改终点与删除不一致。只读查询当前库 `SELECT Task_no, COUNT(*) ... HAVING COUNT(*)>1` 返回 0（`rms_tasks` 共 1 行），故当前不成立；建议现场按同一条 SQL 核对，并优先给 `Task_no` 加唯一/过滤唯一约束（注意历史任务号重用）。验证方法：只读跑重复 SQL，并模拟旧路径中途失败后重跑。
2. **`WCS_CELL.cell_code` 与 `cell_code_wms` 的非唯一性**：`cell_code` 当前 0 重复（只读 `GROUP BY`），但表只有非唯一 `IX_WCS_CELL_CellCode`；`GetCellFromZXY` 用 `.Single()`（`TOP 1`）取一行，`UpdateCellStatusandRunStatus`/`UpdateBarcode` 按 `cell_code` 更新所有匹配行。`cell_code_wms` 当前有 48 组重复（最多 11 行），`SelectCellByCellWMS` 加 `is_delete == true` 后取 `TOP 1`；目前 `is_delete=1` 的重复组为 0，暂不触发。若将来出现同码多行，双深位逻辑货位的清除/有货标记可能落到任意一行。建议加唯一约束或把“逻辑货位”键明确为 `(cell_code_wms,is_delete)`，验证时只读查 `cell_code` / `cell_code_wms` 重复组。
3. **WMS 接口按层计数的内存 `int.Parse`**：`IntermediateDbClient.GetTasksInTask`（`:247-270`）和 `GetTasksChangeLayer(string)`（`:305-342`）先取出全部未完成类型 1/5 行，再对 `START_DEVICE_CODE`/`END_DEVICE_CODE` 做 `Split('-').First()` 后 `int.Parse`；若某行这两个字段为 NULL、空串或改成非数字编码，会在内存抛 `FormatException`/`ArgumentNullException`，使该 WMS 计数接口失败；当前只读核对未发现这类行（`CONTROL_STATUS<900 AND CONTROL_TASK_TYPE=5` 的 START/END 为空或 NULL 计数为 0），所以放待确认。建议 SQL 侧只取必要列/按层过滤，或内存解析失败按“不匹配”处理并记日志。
4. **`GetChargeEndsAsync` 的时间列**：`KernelJobRepository.cs:36-43` 按 `site_id + end_utc >= since` 读取，`vehicle_charge` 只有 `IX_vehicle_charge_start(start_utc,rms_id)` 和 `IX_vehicle_charge_job(job_id)`，没有 `site_id/end_utc` 索引；启动时读 90 天记录，当前 152 行，性能影响小，但若充电记录长期保留会变成全表扫描。列为低优先待确认，不单独立问题。
5. **`KernelAuditRepository.InsertAlarmAsync` 的 `NOLOCK` 任务关联**已单列为 D04-7（低）；如果现场保证 `rms_tasks` 每个 `Rms_Id` 最多一条 1~599 的状态，该风险可关闭。

## 跨范围线索（交给其它对话）

- **A05 / A07**：`BusinessTaskRepository.ScanTasksAsync`（`:44-49`）整表读 `rms_tasks` 无 `NoLock`，会挡住桥接对业务行的写；该条主审 A06 已记，本报告只在“高风险 SQL 清单”列出。
- **A05**：`ArchiveFinishedAsync`（`KernelJobRepository.cs:198-242`）取最早 200 张已结束作业后再剔除未关闭认领，剔除后下一轮仍是这 200 张的窗口饿死，与 D04-2/D04-3 的索引/超时问题会互相放大；本条不重新立条。
- **A07 / A09**：`UpdateProgressIfChangedAsync`（`BusinessTaskRepository.cs:66-81`）的 `status < 600` 条件挡不住“已写 3、确认取货未写成、下一拍按到位写 2”的回退（主审 A07 笔记已记）；`RowAsync` 的 `NoLock` 让“读后在 UPDATE 里再判”成为唯一防护，审计时不要把它当无条件覆盖。
- **A16**：`PersistentKernelAuditSink.WriteAuditAsync`（`RCS.Domain.Kernel/Services/PersistentKernelAuditSink.cs:48-66`）只通过 `GetFencingTokenAsync` 读当前令牌，未校验本地写权令牌；旧实例晚到的审计仍可能以新令牌计算 operation_id 并写入/顶掉新实例同序号的审计（`GetFencingTokenAsync` 见 `KernelAuditRepository.cs:26-33`）。这是写权/审计幂等边界，交给 A16/D01 判断。
- **A06 / A08**：`IntermediateDbClient.CompleteTask`（`:647-657`）和 `VehicleCompleteTask`（`:610-617`）按 `CONTROL_ID` 直接写 999/12，没有 `CONTROL_STATUS < 900` 条件；与主审 A06 记的“报车辆完成不看控制单是否已取消”同类，`CancelTask`/`CompleteTask` 在 WMS 已 900/999 时也可能互盖，交给 A06/A08。
- **A03 / A02**：`DeviceTaskRepository.GetActiveJobIdAsync`（`:47-55`）现改为 `NoLock` 读 `kernel_job`，`PersistentDeviceTaskStore.SaveAsync`（`PersistentDeviceTaskStore.cs:91`）把读到的作业号写进 `device_task.job_id`；可能读到未提交/即将回滚的作业而挂上脏 job_id，只影响设备任务追溯/归档关联，交给 A03/A02。
- **A10 / A15**：`T_DEVICE_TASK` 缺 `(TASK_GROUP,...)` 索引（D04-4）、`WCS_CELL.cell_code` 非唯一（待确认 2）以及 `T_DEVICE_TASK` 索引脚本与实际库差异，交给 A10/A15 的索引清单；本报告只补 SQL 使用侧证据。
- **D02**：`MssqlDapperContext.NormalizeParam` 把 `DateTime` 统一交 `DbType.DateTime2`，而 `rms_tasks/rms_tasks_his/T_DEVICE_*` 的本地时间列是 `datetime`；`rms_tasks_his.end_time` 等旧表按时间比较时可能因隐式转换用不上索引，访问层规则由 D02 统一判断；D04 只在清单里点了 `rms_tasks_his` 的归档路径。
- **D01**：`GetGroup`（`InstructionRepository.cs:83-91`）的 `NoLock` 扫描 + 逐行主键加锁，以及与 `DeleteInstruction` 逐行删的顺序，可能与其他事务形成锁等待次序；本报告只判断 SQL 结果与索引，锁顺序交给 D01。
