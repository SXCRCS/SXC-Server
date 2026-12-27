# V02 复核：数据库结构与SQL

- 审查范围：`A10-表结构四处比对.md`、`D04-仓储与SQL正确性专项.md` 的全部高/中问题及主要低等级问题；`_实际库结构-20261226.md`；`A05-推送通道与归档清理.md`、`A15-地图仓储与死代码.md` 在本轮复核时**尚未生成**，只能按 `内核第三轮审核-分对话索引.md` 里主审笔记中与结构/SQL 相关的条目核对（已在每处标注）。只读：未改源码、配置、测试、数据库，未编译、未启动程序，未做压测。
- 实际看过的主要文件 / diff：`A10-表结构四处比对.md`、`D04-仓储与SQL正确性专项.md`、`_实际库结构-20261226.md`、`内核第三轮审核-分对话索引.md`、`内核两份评审-核实结论.md`；`KernelJobRepository.cs`、`KernelRuntimeRepository.cs`、`KernelAuditRepository.cs`、`BusinessTaskRepository.cs`、`DeviceTaskRepository.cs`、`InstructionRepository.cs`、`DeviceRepository.cs`、`KernelProjectionRepository.cs`、`CellCommonRepository.cs`、`RMSTaskHisRepository.cs`、`RMSTaskRepository.cs`、`SimulationResetStore.cs`、`IntermediateDbClient.cs`、`MssqlDapperSchema.cs`、`MssqlDapperContext.cs`、`ConditionExpression.cs`、`Operator.cs`、`ArchiveKernelRecordCommandHandler.cs`、`DeleteKernelRecordCommandHandler.cs`、`ArchiveDeviceTaskCommandHandler.cs`、`KernelService.cs`、`CommandBus.cs`、`Enums.cs`（`KernelHistory`）、`PersistentJobStore.cs`、`PersistentKernelAuditSink.cs`、`InMemoryKernelStore.cs`、`BusinessFlowReadModel.cs`、`BusinessBridge.cs`（扫描/分组）、`KernelPersistenceConverter.cs`、`Version_007/011/021/024.cs`、`KERNEL_TABLES@001.sql`、`Startup.cs`、`Jobs/DeviceTaskArchiveJob.cs`、`Jobs/KernelHistoryCleanupJob.cs`、`RecurringJobBuilder.cs`、实体 `*/Entities/*.cs`；`git status/diff`（144 项；`IntermediateDbClient.cs` 无未提交改动，`InsertAMTask` 条件为 HEAD 既有写法）。
- 结论摘要：A10 的 13 条、D04 的 9 条逐条复核，**未发现高等级问题，也没有发现需要整条推翻的条目**：A10-6（中）与 A10-10（中·待确认）成立，D04-1/2/3 三条中等级均成立（D04-2、D04-3 与 A10-2 是同一组索引事实，三份报告一处低、两处中，建议合并为一条并按"低~中（取决于积压）"定级）；另发现 2 条低（V02-新1、V02-新2）。独立核对：31 张内核表的实体属性与库列除已报的 `kernel_job_his.his_id`、`WCS_CELL.create_user_id/update_user_id` 外完全一致，类型族无差异；Dapper 空集合 `IN` 不报错、nvarchar→int 实测复现 A10-6 的触发条件。主审索引有 3 处事实/引用需更正（见第 5 节）。

## 0. 复核环境与独立核对（只读）

- 本机库 `SSRCS_SXC_NEW_TEST`：`is_read_committed_snapshot_on=False`、`snapshot_isolation_state=OFF`、`compatibility_level=130`、`__VERSION` 0~25 共 26 行、`kernel_route_seq` 存在（start 1 / inc 1 / 当前 15379）。只用 SELECT（`sys.indexes`、`sys.columns`、`COUNT/GROUP BY`、`INFORMATION_SCHEMA`），没有 DDL/DML/锁表。
- 与 A10 结论一致的**独立**核对：
  - 实体属性 × `sys.columns`（31 张内核表）：全部一致，只有 `kernel_job_his` 库多 `his_id`、`WCS_CELL` 库多 `create_user_id`、`update_user_id`（即 A10-5/A10-8）；C# 类型族（int/long/string/bool/Guid/DateTime/byte/decimal/float）与库类型逐一比对无差异。`rms_tasks`、`rms_tasks_his`、`rms_vehicles` 的 `ERROR_DURATION`、`Tenant_id` 是注释掉的属性，不计差异。
  - 索引目录（只读重查）：`kernel_audit` 只有 PK(audit_id) 与 UQ(site,operation,kind)；`outbox_msg` 只有 PK、IX(site,aggregate_type,aggregate_id)、IX(site,published_at_utc,next_retry_utc)；`outbox_msg_his` 只有 PK、IX(site,seq)、IX(site,aggregate...)；`move_request_his` 只有 PK(site,request_id)、IX(job_id,claim_version)、IX(current_route_id)；而 `kernel_audit_his`(site_id,at_utc) 聚集、`kernel_job_his`(site_id,updated_at_utc)、`device_task_his`(created_at_utc) 都有时间索引；`T_DEVICE_TASK` 只有 PK；`IO_CONTROL.MANAGE_ID` 无唯一约束。→ 支撑 D04-2/3/4、A10-2 的索引事实。
  - 机器复核 A10-6：`rms_tasks.deal_flag = nvarchar(50)`（`INFORMATION_SCHEMA.CHARACTER_MAXIMUM_LENGTH=50`），实体按 `int` 映射。
  - 只读值复核 A10-1：`kernel_job` 5 行 `service_point_key/port_key/lane_json/deadline_utc` 全 NULL；`outbox_msg` 6 行 `published_at_utc/next_retry_utc` 全 NULL、`retry_count` 全 0；`move_request` 10 行 `goal_axis` 全 NULL、`remaining_intent_json` 全为 `"null"`；`vehicle_intent` 2 行 `eligible_since_utc/queue_deadline_utc` 全 NULL；`vehicle_runtime` 13 行 `req_no_progress/req_recovery_since_utc` 全 NULL、`last_operation_id` 13/13 非零（与"下一次写变全零"的推断一致）。
- **Dapper 行为实测**（Dapper 2.1.35，本机库只读 `SELECT`）：
  - 空 `List<string>` 作为 `IN @p` 参数：查询正常执行、返回 0 行（会展开为 `IN (NULL)` 一类），**不会**语法报错。因此"`ArchiveFinishedAsync` 在无已完成作业时 ids 为空会不会每轮抛错"这一怀疑排除。
  - nvarchar 列映射到 int 属性：`'0'`→0、`'42'`→42；`'abc'`、`''` 抛 `Error parsing column ... (String)`；`NULL`→0。→ A10-6 的"非数字/空串会让扫描抛异常"链路成立，`NULL` 本身不是触发条件。
- **本机库归档现状（只读）**：4 张 `Completed` 作业（RMS-6133/6138/6140/6142）各有 1 条 `claim_fence`、0 条 `state='Admitted'` 的 `move_request`，按 `ArchiveFinishedAsync` 规则**应当**能归档，隔夜仍在 `kernel_job`；`device_task` 24 条全 `active=0` 仍未迁；`kernel_audit` 36、`outbox_msg` 6、`device_task`/`kernel_job` 的 `updated_at_utc` 都停在 2026-12-25 14:06 UTC，而现在是 2026-12-26 19:27 UTC。→ 该库没有归档跑过的痕迹（与 A05 主审笔记"清历史一次没在真库跑过"同类）。因此下面对归档/清理的判断以代码 + 索引目录为证，不是实测运行结果。

## 1. A10 复核表

| 编号 | 原级别 | 复核结论 | 独立核对依据 / 反证 |
|---|---|---|---|
| A10-1 | 低 | **成立** | 代码赋值点 + 只读值全部复核（见第 0 节）；`KernelJobRepository.BuildJobUpdateParameters:274-311` 确实含 `service_point_key/port_key/lane_json/deadline_utc`，`PersistentJobStore.ToRow:307-337` 不赋值；`KernelRuntimeRepository.cs:132-145` 按全部非标识列更新，`last_operation_id` 会被 CLR 默认值覆盖。反查：无第二处写者，与报告一致。 |
| A10-2 | 低 | **成立（与 D04-2/D04-3 重复）** | `sys.indexes` 重查逐条对上（第 0 节）；`KernelJobRepository.ArchiveOutboxAsync:132-145`、`KernelAuditRepository.ArchiveAuditAsync:56-69` 无 NOLOCK，`KernelRuntimeRepository.DeleteHistoryAsync:265-298` 有 NOLOCK。与 D04-2/D04-3 是同一组事实，建议汇总时合并为一条。 |
| A10-3 | 低 | **成立** | `IO_CONTROL` 实体 22 个属性 vs 库 27 列（只读 `INFORMATION_SCHEMA`/实体文件）；`IntermediateDbClient.ArchiveTask:866-893` 显式 `new()` 不含 `LOGIC_AREA/CELL_MODEL/WORK_MODE/GOODS_NUM/VEHICLE_ID`。 |
| A10-4 | 低 | **成立** | `Enums.cs:228-240` 的 `KernelHistory` 只有 5 张；`KernelHistoryCleanupJob.cs:7-8` 只清这 5 张；`vehicle_alarm` 10422、`tick_epoch` 222、`vehicle_charge` 152（只读，行数一致）。 |
| A10-5 | 低 | **成立** | 机器比对实体属性时唯一"库多列"的表之一；`PK_kernel_job_his(his_id)`、实体继承 `site_id+job_id`。当前无按实体更新历史表的调用。 |
| A10-6 | 中 | **成立（触发待现场）** | 类型差异确定；Dapper 实测：`'abc'`、`''` 抛 `Error parsing column`，`'0'` 不抛（第 0 节）。`BusinessTaskRepository.ScanTasksAsync:44-49` 整行映射、`BusinessBridge.cs:244-249` 捕获后重试。反证：现库值 1/1475 行全是 `"0"`，当前不会抛。 |
| A10-7 | 低 | **成立** | 类型/列差异独立复核；`RMSTaskHisRepository.ArchiveRmsTask:47-79` 的 `new()` 不含 `Error_SplitStatus/CannelVehical/remarkGuid`；库 `rms_tasks_his` 28 列、`Rms_Id bigint NULL`。 |
| A10-8 | 低 | **成立** | 机器比对：`WCS_CELL` 实体 32 属性 vs 库 34 列，缺 `create_user_id/update_user_id`；`KernelProjectionRepository` 按 `cell_Id` 更新、不整行写，无当前影响。 |
| A10-9 | 低 | **成立** | `AutoMapper.cs:228` 明确 `Ignore`；`cell.default_axis` 库中均为 NULL；模型无该字段。 |
| A10-10 | 中·待确认 | **成立（结构）/ 待确认（触发）** | 无 `Task_no` 唯一约束（普通索引 `IX_rms_tasks_TaskNo`）；`BusinessTaskRepository.RowAsync:52` 是 `Take(1)` 无排序；`BusinessBridge.cs:258` `GroupBy(r.TaskNo).First()`；只读重复检查 0 组。**与 D04 待确认 1、A10-10 本身同源，请汇总时只留一条。** |
| A10-11 | 低·待确认 | **部分成立（结构成立，当前触发路径不成立）** | `move_request_his` PK(site,request_id) 确实不含认领版本；但正常清理顺序 `Audit→Outbox→DeviceTask→MoveRequest→Job`（`Enums.cs:224-240`）且"一张表没删完就 return"（`KernelService.cs:83`）使"作业历史已删、请求历史仍在"的组态做不出来；`KernelService.DeleteHistory:72-85` 还会先清请求后清作业。只剩手工/单表删的路径，维持待确认。 |
| A10-12 | 低·待确认 | **成立（结构）/ 待确认（触发）** | `cell_code` 无唯一约束（`IX_WCS_CELL_CellCode` 普通索引）、当前 0 重复；`cell_code_wms` 48 组重复、最大 11 行（只读，与 D04 待确认 2 一致），`is_delete=1` 的重复组为 0。与 D04 待确认 2 重复。 |
| A10-13 | 低·待确认 | **成立，行号需更正** | 4 处"按组首列 `IF COL_LENGTH` 后一次 ADD 整组"属实：`Version_011.cs:22-23`、`Version_011.cs:37-38`、`Version_021.cs:16-17`（报告写 17-18）、`Version_024.cs:15-16`（报告写 17-18）；现库列齐全。 |

## 2. D04 复核表

| 编号 | 原级别 | 复核结论 | 独立核对依据 / 反证 |
|---|---|---|---|
| D04-1 | 中 | **成立** | `MssqlDapperSchema.BuildInsert:62-82` 不使用 `_where`，`Add:198-221` 只调 `BuildInsert`；`IntermediateDbClient.cs:758` 的 `Where` 在 `:759` 的 `Add` 之前，等待落空；`IO_CONTROL.MANAGE_ID` 无唯一约束（只读）。**补充反证**：即使把 `Where` 接进 SQL，这个谓词 `MANAGE_ID != @id \|\| MANAGE_ID == "0"` 方向本身是反的（表里存在任一别的单就满足），所以修的时候不能只把 `Where` 搬到 `INSERT…SELECT`，必须重写谓词；`InsertAMTask` 的返回值永远走 `controlId != 0` 分支（`:780-792`），也没有按影响行数判断。`IntermediateDbClient.cs` 无未提交改动，此问题为 HEAD 既有。 |
| D04-2 | 中 | **成立（索引与超时都属实）；级别建议与 A10-2 统一** | 索引缺口只读确认；`ArchiveKernelRecordCommandHandler.cs:27-34` 未调用 `SetCommandTimeout`，`MssqlDapperContext.cs:34` 默认 null → SqlClient 默认 30 s；对照 `DeleteKernelRecordCommandHandler.cs:37` 设 300 s。当前 `kernel_audit` 36、`outbox_msg` 6 行。与 A10-2 完全重复（A10 记低）。 |
| D04-3 | 中 | **成立（索引与清理入口属实）；一处描述需改** | 索引缺口只读确认；`KernelService.cs:77-83` 确实"上一张表没删完直接 return"。**更正**：报告说"清理第一张 Audit 表遇积压时"，但 `kernel_audit_his` 有 `(site_id,at_utc)` 索引（只读），真正的阻塞点是第 2 张 `outbox_msg_his`（缺 `updated_at_utc` 索引）以及若轮到的 `move_request_his`；把 Audit 说成无索引表会误导优先级。与 A10-2 重复（A10 记低）。 |
| D04-4 | 低 | **成立** | `InstructionRepository.GetInstructions:27-53` 按 `TASK_GROUP/TASK_ROUTE/TASK_STATUS/TASK_NUMBER` 过滤且无 NOLOCK；`GetGroup:83-91` 的 NoLock 改进只覆盖 `GetGroup`；`LiftServiceProvider.cs:180,193,201` 仍调 `GetInstructions`；`T_DEVICE_TASK` 只有 PK（只读）。 |
| D04-5 | 低 | **成立** | `CellCommonRepository.UpdateCellStatusandRunStatus:182-189` 算出 `intrun_status` 未用，`Update` 只有 `cell_status`；调用方 `BusinessTaskRepository.cs:113,131`。 |
| D04-6 | 低 | **成立** | `IntermediateDbClient.GetCrossTask:479-487` 条件 `CONTROL_TASK_TYPE == 99 && CONTROL_TASK_TYPE == 5` 恒假，必然返回 0；无状态过滤、无 NOLOCK。 |
| D04-7 | 低 | **成立** | `KernelAuditRepository.InsertAlarmAsync:75-82` 是 `rms_tasks` 无 NOLOCK + 无 `OrderBy` 的 `FirstOrDefault`；`rms_tasks.Rms_Id` 无索引（只读索引目录），会扫表；当前 `rms_tasks` 1 行。 |
| D04-8 | 低 | **成立** | `DeviceRepository.LockDevice:88-101`、`UnlockDevice:106-123`、`LoadRoute:249-263` 都是先 SELECT 再整列 UPDATE，无 `UPDLOCK`/版本条件；`BusinessTaskRepository.cs:165,234,239` 在桥接里可达。`T_DEVICE_MAIN`、`T_DEVICE_ROUTE` 都无版本列。 |
| D04-9 | 低 | **成立** | `BusinessFlowReadModel.ReadRecentAsync:38-52` 对 `IO_CONTROL` 无 WHERE、无 TOP 全表全列 `Select()`（NOLOCK），之后才内存截取；只读现状 1461 行中 900/999 占 1458 行。 |

## 3. 重点条目结论（含反证）

### 3.1 归档窗口饿死（A05-1，主审笔记 `索引.md:31`）——**成立**
- 位置：`RCS.Infrastructure.Repository/KernelJobRepository.cs:198-242`（取批 201-207、剔除 209-214、返回 241）、`RCS.Application.Command/Implements/KernelService.cs:54-59`。
- 复核：先 `ORDER BY updated_at_utc` 取最早 200 张已完成作业（`Take(200)`），再一次性 `RemoveAll` 掉"有 Admitted 行走请求或没有 claim_fence"的；**剔除后没有回补**，因此只要最早那批里有 200 张始终关不掉，后面的已完成作业永远不会被选到；同时返回 `jobs.Count + loose.Count` 会小于 200，`KernelService.cs:58` 直接 break。反证：只读检查本机 4 张已完成作业均无 Admitted 请求且都有 fence（可归档），今天没有卡住的单，所以现状没触发；触发前提就是主审笔记写的"攒出 200 张"。与 A08"完成时 CloseClaim 不检查返回值、崩溃后没人补 fence"叠加会把这类单积到 200 张，请汇总时把 A05-1 与 A08-1 放在一起评估。A10-2 的 `kernel_job` 缺 `updated_at_utc` 索引会让这里的排序/扫描变重，但**不**改变饿死逻辑。

### 3.2 清理/归档取批与索引（D04-2、D04-3、A10-2）——**成立，三份重复，建议合并定级**
- 事实均已只读复核：缺索引的表是 `outbox_msg_his`、`move_request_his`（清理侧），以及 `kernel_audit`、`outbox_msg`、`kernel_job`（归档侧）；`kernel_audit_his`、`kernel_job_his`、`device_task_his` 有时间索引；`device_task` 归档有 `IX_device_task_archive(active,updated_at_utc)`，不慢。
- 级别冲突：同一组事实 A10-2 记低、D04-2/D04-3 记中。以当前行数（最大 `outbox_msg_his` 6360、`move_request_his` 2770）看**低**；只有在积压到每批 30 s/300 s 打不住时才升中。建议合并成一条，定为"低（积压后升中）"，并把 D04-2 的超时对比（归档未设、清历史设 300 s）保留在同一条里。
- 反证/边界：`DeleteHistoryAsync` 的清理读取都带 NOLOCK，不会挡写；归档的两条取批**没有** NOLOCK，但 READ COMMITTED 的共享锁在语句结束即放，影响是语句内的扫描时间与对同表未提交写入的等待，不是整笔事务持有的锁。另确认：空 ids 的 `IN @p` 不会报错（第 0 节），所以"无已完成作业时归档每轮抛错"不成立。

### 3.3 SQL 拼接/参数（D04 摘要）——**成立**
- 仓储目录与 `RCS.Infrastructure.Interface` 内检索 `.Where("`/`.OrderBy("`/`Having("`/`GroupBy("` 为 0 处（全走表达式树，闭包值绑定成 `@pN`）；原始 SQL 只在 `SimulationResetStore.cs:73-111`（表名来自常量/程序生成 schema，业务值走参数）与 `MssqlDapperContext.NextSequence*:36-57`（sequence 名由 `[\w]` 校验，插值到 `[dbo].[...]`）。未发现可注入路径，与 D04 一致。

### 3.4 无 NOLOCK 扫描——**成立，范围与 A06/A10 重叠，不另立条**
- `BusinessTaskRepository.ScanTasksAsync:44-49`（内核业务单扫描，整表，无过滤/无 NOLOCK）；`KernelAuditRepository.ArchiveAuditAsync:56-69`、`KernelJobRepository.ArchiveOutboxAsync:132-145`、`ArchiveFinishedAsync:201-207`（归档，无 NOLOCK）；`KernelAuditRepository.ClearAlarmsAsync:89-105`（`vehicle_alarm` 复位，无 NOLOCK，且逐行 UPDATE，无匹配索引）；`KernelAuditRepository.InsertAlarmAsync` 的 `rms_tasks` 扫描（D04-7）。以上在 A06/A07/A10/D04 已有对应条目。

### 3.5 表结构四处一致——**A10 结论未被推翻**
- 我独立做的是实体↔库列/类型族与索引目录两段；A10 做的脚本↔库逐列比对中，我抽查了 `Version_007/011/021/024`、`KERNEL_TABLES@001` 的 `kernel_route_seq` 与相关列，未发现反例。唯一注意：`business_flow_segment`/`business_flow_trace`（Version_007、非内核表）不在 A10 的 31 张表里，我核对了其脚本/库/实体列与长度（`NVARCHAR(64)` 等按 `max_length` 字节读均一致），无结构问题；是否纳入 A10 范围由汇总决定。

## 4. 新发现

### V02-新1【低】归档三类记录共用一个事务，一张表慢下来会把另外两张的归档一起拖到超时回滚
- 位置：`RCS.Domain.Kernel/CommandHandlers/ArchiveKernelRecordCommandHandler.cs:29-34`（审计、出箱、作业依次在同一个命令里）；`RCS.Infrastructure.Repository/KernelAuditRepository.cs:56-69`、`KernelJobRepository.cs:132-145`、`:198-242`；`RCS.Infrastructure.Database/Repository/DependencyInjection.cs:21`（`IDefaultDb` scoped，同一工作单元共用同一事务）；`MssqlDapperContext.cs:34`（未设超时→30 s）。
- 触发步骤：1) `kernel_audit` 或 `outbox_msg` 因积压变大（D04-2 的无索引全表扫）；2) `ArchiveAuditAsync`/`ArchiveOutboxAsync` 的单条 SELECT 超过 30 s 抛 SqlException；3) `ArchiveKernelRecordCommandHandler` 是一个命令、一个事务，异常导致 `UnitOfWork` 整笔回滚，本轮三项都没做成；4) 下一分钟重来，仍是同样的扫描，作业归档也一直轮不到。
- 证据：三个调用在同一 Handler 顺序执行、没有 try/各表容错，且没有 `SetCommandTimeout`；`KernelService.cs:54-59` 只按 `command.Archived`（`Math.Max` 三表）决定是否继续下一轮，异常会直接冒到 Hangfire。
- 后果：审计/出箱积压会变成"归档总开关"，`kernel_job`/`claim_fence`/`move_request` 的释放也停住；不写坏数据，但实时表持续涨。级别低（当前 36/6 行）；与 D04-2、A05 的归档/积压事项叠加出现。
- 反查：`DeleteKernelRecordCommandHandler` 是"单独一个短事务"（`:9-11` 注释），归档却把三张表绑在一起；把三张表拆成各自工作单元即可消除互相拖累。`ArchiveDeviceTaskCommandHandler` 是独立命令，不受影响。
- 建议：三表各用一个命令/短事务；`ArchiveKernelRecordCommandHandler` 显式设超时（参考清理的 300 s 或按表分别设）；每表返回计数并打点，不用 `Math.Max` 汇总。
- 复现/状态：由代码 + 索引目录证明；未压测。A05 正式报告未生成，可能与其中归档事务范围一条重叠，汇总时合并。

### V02-新2【低】归档取批无 ORDER BY；缺时间索引时 `ArchiveFinishedAsync` 的 UPDLOCK 会锁到超出入选的已完成作业
- 位置：`RCS.Infrastructure.Repository/KernelJobRepository.cs:201-207`（`Lock.Ulock` + `OrderBy(updated_at_utc)` + `Take(200)`）；`KernelAuditRepository.cs:58-62`、`KernelJobRepository.cs:134-138`（归档取批无 `OrderBy`）；`RCS.Infrastructure.Database/Seedwork/MssqlDapperSchema.cs:519-531`（`Ulock → "UPDLOCK, ROWLOCK"`）。
- 触发步骤：1) 某 site 有大量已完成作业（>200）；2) `ArchiveFinishedAsync` 走 `IX_kernel_job_status(site_id,status)` 找所有 Completed/Cancelled，再按 `updated_at_utc` 过滤并排序——没有 `(site_id,updated_at_utc)` 索引，必须读全所有已完成行；3) U 锁在 READ COMMITTED 下持到事务结束，因此被锁的不只是 TOP 200，而是该 site 的全部已完成作业行；4) 同期内核若对某张已完成作业晚写（例如同号作业重入时 `KernelJobRepository.OverwriteFinishedJobAsync:188-191` 按状态做 UPDATE），会等归档事务。另外审计/出箱取批没有 `OrderBy`，TOP 200 选哪一批不确定，归档顺序不按时间。
- 证据：索引目录（第 0 节）无 `kernel_job(site_id,updated_at_utc)`；`MssqlDapperSchema.Lock` 映射如此；晚写路径见 `OverwriteFinishedJobAsync:188-191`。
- 后果：锁范围放大、等待/锁升级风险与归档批次不确定性；不改变归档判定与数据正确性。当前 `kernel_job` 5 行，实际影响可忽略，与 D01/A05 的锁范围事项重叠。
- 反查：给 `kernel_job` 补 `(site_id,updated_at_utc)`（A10-2 已建议）可把 U 锁收敛到入选行；归档取批加 `OrderBy` 可保证"最早的先归档"。`device_task` 归档有 `IX_device_task_archive(active,updated_at_utc)`，不走这里。
- 建议：优先补时间索引（同 A10-2）；归档取批加 `OrderBy`；若不想长时间持 U 锁，可先无锁取批再按主键加 U 锁（`UpsertMoveRequest` 已是这种"不锁空档"的思路）。
- 复现/状态：由代码 + 索引目录证明；未压测。

## 5. 对主审笔记 / 输入报告的更正（不覆盖主审文件，仅记在这里）

1. `内核第三轮审核-分对话索引.md:38` 说 `DeleteKernelRecordCommandHandler.cs:23-27` "写五张表都没有时间索引"：代码原文是条件句"没有时间索引的表…"，不是"五张都没有"；库里实际两缺（`outbox_msg_his`、`move_request_his`）三有（`kernel_audit_his`、`kernel_job_his`、`device_task_his`）。A10 已指出，复核确认。
2. `索引.md:152` 说"结构快照漏了 move_request_his"：现快照已包含（`_实际库结构-20261226.md:26` 行数 2770、`:408-437` 列、`:1080-1083` 索引），此笔记应更新。
3. `索引.md:161` 说"结构快照把长度写成 100"：快照括号里的数字是 `sys.columns.max_length` 字节（A10 第 0 节已说明），`nvarchar(100)` 就是 `NVARCHAR(50)`，快照没有写错；以 `INFORMATION_SCHEMA.CHARACTER_MAXIMUM_LENGTH` 复核为 50。
4. A10-13 的 `Version_021.cs`、`Version_024.cs` 行号分别为 16-17、15-16（报告写 17-18），`Version_011` 的行号正确。
5. A10-11 的标题/描述建议把"主键挡住请求号再出现"限定为"结构风险"，因为按现行清理顺序触发条件做不出来（见复核表）。

## 6. 待确认

- 归档/清理**从未在本机真库跑过**（第 0 节：昨日 4 张已完成作业、24 条已结束后设备任务、36 条审计、6 条出箱仍在实时表）。所有归档窗口饿死、索引缺口、30 s/300 s 超时的结论都只有代码/索引目录证明，没有真库运行数据；建议现场用一次只读 `sys.dm_db_index_usage_stats` + 实际 Hangfire 执行记录确认归档是否真的在按 `0 * * * * ?` 跑（`RCS.Presentation.Rest/appsettings.json:267-273`）。
- A10-6 的触发（`deal_flag` 为非数字/空串）未复现：需现场核对 WMS 写入值；其余 4 条 A10 待确认项（A10-10/11/12/13）维持原状。
- D04 待确认 1（`Task_no` 重复）与 A10-10 同源；D04 待确认 2（`cell_code`/`cell_code_wms` 重复）与 A10-12 同源，汇总时各留一条。
- `kernel_job` 记录数为 5 但 4 张已完成长期未归档：若现场确认 Hangfire 确实启用了 `DeviceTaskArchiveJob`（`Startup.cs:129`）而仍不归档，需要再按 V02-新1/D04-2 验证原因；当前只能确认"本机库没有跑过的痕迹"。

## 7. 跨范围线索（交给其它对话）

- **V01 / D01 / A05**：`ArchiveFinishedAsync` 的 `UPDLOCK` 在无 `(site_id,updated_at_utc)` 索引时锁到全部已完成作业（V02-新2）；`ArchiveAuditAsync`/`ArchiveOutboxAsync`/`ArchiveFinishedAsync` 都无 NOLOCK，READ COMMITTED 下持语句级 S 锁，锁顺序为"审计→出箱→作业 U 锁→写 his→删原件"，与内核写作业的事务（`OverwriteFinishedJobAsync`、`PersistentJobStore` 提交）是否成环请按真实事务边界判断。
- **A05 / A08**：归档窗口饿死确认成立（3.1）；`DeviceTaskArchiveAsync` 走了 `IX_device_task_archive`，不慢。`V02-新1` 的"三表同事务"请与 A05 的归档事务范围合并。
- **A15**：`SimulationResetStore` 的 `TABLOCKX`/`Serializable` 属 V01/A15；本报告只确认其原始 SQL 做了参数化、无注入。
- **D02**：`MssqlDapperSchema.Add` 不拼 `_where` 是 `InsertAMTask` 重复建单的根因（D04-1）；`Add`/`AddRange` 用 Dapper 默认参数类型，插入侧未走 `NormalizeParam` 规则（A11 已记）。
- **A02 / A03**：`KernelJobRepository.OverwriteFinishedJobAsync:188-191` 只能在行仍是 Completed/Cancelled 时更新，且先插入 his 副本；与归档 U 锁的等待关系交给 A02/A03。
- **A16**：归档/清理是否真的运行、本机库"隔夜未归档"的验证缺口，建议补进测试缺口清单（`DeleteHistory`/`DeviceTaskArchiveJob` 无真库/重启用例，`索引.md:223-236` 同类）。
