# P0-A：请求准入 / 请求账本 / 认领 fence 进内核单写者 —— 设计清单（待确认）

> 起因：评审 A-1（`KernelMoveGateway.SubmitAsync` 拆锁后 `InFlight` 竞态）。根因是请求状态机放在内核单写者外，网关只好自造并发控制（`_opGate` + `_lock` + `InFlight` + 锁外写回 + 补发取消）。
> 决定（2026-12-11）：不打补丁，走彻底解耦——准入、账本、fence 进内核循环，网关只剩翻译。
> 本清单确认后再动代码。标【需确认】的是需要你拍板的点。

## 1. 目标形态

| 现在（网关） | 之后（内核循环内） |
|---|---|
| `GatewayJournal.Requests` + `InFlight` + 锁外写回 | 请求账本（内存，归 `RequestTracker`），准入与登记在 `SubmitBeginAsync` 同一条消息里完成；规划在途沿用已有的 `PlanningInFlightCount` |
| `ClosedFence`（内存，重启即丢） | 认领 fence：内核内存集合 + **同步落库**；提交第①段和第③段（规划结果提交）都查 |
| 授权 / 充电位用途 / Build / Config / 代次在网关锁内核对（与内核接收之间有时间差） | 全部在第①段核对，与登记、接收同一时刻 |
| `CloseClaimAsync` = 网关快照 + N 次 `ManualAsync(CancelRoute)` + 补发取消 | 一条内核写消息：落 fence → 取消该认领的路线 / 排队 / 续程 → 返回 Closed / Closing |
| `QueryRequestsAsync` = 内核快照 + 网关折叠审计事件（游标、缺口、重启降级） | 一条内核查询消息，直接按账本 + 实时槽位答；网关不再消费审计事件 |
| 人工移车直接调 `SubmitMoveAsync`，绕过 fence | `SubmitMoveAsync` 必须声明来源（见 D2），人工走同一准入，按 Manual 豁免认领要求 |

## 2. 需要拍板的设计点

**D1 车辆代次依据【需确认】**
现状：网关比对的是策略层 `StrategySnapshotBuilder` 的局部代次（按车辆视图指纹变化递增，状态在 builder 里，不在内核）；内核自己的 `VehicleRuntime.Generation` 语义不同（只用于规划依据校验）。
- 方案 A（推荐）：把 builder 的指纹规则抽成 `Strategies.Rules` 里的纯函数，请求携带"依据指纹"（64 位哈希，正好放进 `move_request.expected_vehicle_generation` BIGINT 列），内核第①段对当前车辆视图算指纹比对。语义与现在完全一致，内核不需要维护策略层计数器；builder 的计数器仍留给策略层内部用。
- 方案 B：改用内核 `VehicleRuntime.Generation`。语义变了（内核代次在许可、提交、取消时都会自增），策略侧 `AssignmentBasis.VehicleGeneration` 要跟着改，误拒风险大。不推荐。

**D2 请求来源 / 用途【需确认】**
`DispatchPurpose` 在策略层，内核 Runtime 不应反向依赖它。内核新增枚举 `MoveAuthority { Business, Charging, Manual, Evasion }`（放 `Enums\Enums.cs`），网关把 `DispatchPurpose` 映射过去：JobEmpty / JobLoaded / Relocation / LayerRebalance → Business。
`ISiteRuntime.SubmitMoveAsync` 增加**必填**的来源参数（不给默认值）：所有调用方都必须声明，绕过入口从结构上消失。目前只有两个调用方（网关、`KernelManualCommandHandler.cs:175`）。

**D3 请求账本存储**
- 复用库里已建未用的 `move_request` 表（`KERNEL_TABLES@001.sql:233`，列已包含 job / claim / 用途 / 目标 / 三项依据 / payload_hash / state / reject_reason / current_route_id / version），不新建表。
- 内存账本放进现有 `RequestTracker`（它本来就管请求身份和唯一结束出口），不新建 .cs。
- 写库时机：准入登记、确定拒绝、请求结束（`EndRequestAsync` 唯一出口）各写一次，**异步写**（沿用 `ObserveAsyncWrite` 观测失败）。理由：丢一条账本行的后果只是重启后同号重发被重新准入——内核按请求号幂等，且认领已被执行器关闭的会被 fence 拦住；不值得在循环热路径上多一次同步落库。
- 清理：认领关闭且其下请求全部结束后，内存账本移除；库里行保留（审计）。

**D4 认领 fence 存储【需确认：要新建文件】**
fence 要拦"还没登记的段"，不能挂在 `move_request` 行上，需要新表 `claim_fence(site_id, job_id, claim_version, closed_at_utc)`。按现有迁移约定需要新增：
- `Migrations\Scripts\SqlServer\KERNEL_TABLES@004.sql`（+ 对应 INDEXES / COMMENTS @004）
- `Migrations\Version_006.cs`
- 实体 `Entities\claim_fence.cs`
fence **同步落库**（它是安全屏障，必须先持久再返回 Closing / Closed）。

**D5 查询结果的分层**
内核查询消息只返回事实（账本准入结论、结束结局、当前是否被槽位持有 / 活跃 / 收尾中、是否已请求撤销、最近路线号与状态原因）；`RequestState` 分类仍由 `Strategies.Rules.RequestProgressRules` 在网关侧做。依赖方向保持：策略 → 内核。
网关的审计事件消费（`FeedCursor`、缺口 / 重启告警、`Progress` 折叠）整体删除；`DescribeRequest` 改读账本里的最近路线状态。

**D6 验证方式【需确认】**
仓库里没有测试项目。评审记录提到的 `Phase4Validation.csproj` / `kernel-regression`（15/15 PASS）不在 sswcs_-rcs 里：它在哪？还是新建一个测试项目（新项目也需要你同意）？

## 3. 内核内的流程

**提交 `SubmitMoveAsync(…, authority, basis)`**
1. 第①段（`SubmitBeginAsync`，循环内）依次：账本去重（同号同 payload → 回既有结论；同号异 payload → `IdempotencyConflict`）→ 现有的已完成 / 墓碑 / 槽位幂等 → 授权（非 Manual / Evasion 必须有 JobId + ClaimVersion）→ 充电位用途 → fence → Build / Config / 依据指纹 → 登记账本 → 原有通用校验与排队 → 规划草稿。
2. 第②段线程池规划（不变）。
3. 第③段（`SubmitFinishAsync`）在提交前补一项前提：认领已被 fence 或请求已被撤销 → 丢弃草稿，结论 = 拒绝（ClaimClosed / Cancelled），写账本。**这一步替代了网关的 InFlight + 补发取消。**

**撤销 `CancelRequestAsync(requestId)`**（新写消息）：账本记撤销；规划在途 → 由第③段丢弃；在槽位上 → 与 `CancelRoute` 同样的处理，只作用于持有该请求的槽位。终态仍以停稳证据 / 结束出口为准。

**关闭认领 `CloseClaimAsync(jobId, claimVersion)`**（新写消息）：同步落 fence → 对持有该认领（`Route.Job` / `Pending.Job` / `Continuation.Job` 的 JobId + ClaimVersion）的车做取消 → 全部无路线、无排队、无续程、不在收尾中才回 Closed。

**查询 `QueryRequestsAsync(ids)`**（新查询消息）：一次取数，按 D5 返回事实。

**恢复**：`KernelStoreSnapshot` 增加账本行与 fence；`RecoveryService` 在逐车重建之前还原 fence 和账本（恢复本身是写消息，之后的提交天然排在它后面）。

**ConfigVersion**：会话内不变（`StrategyConfig` 取自 `Publication.ConfigVersion`），在 `KernelSessionFactory` 构造内核时注入。

## 4. 网关精简后

`KernelMoveGateway` 只做：`MoveRequest` → 内核参数（含 `MoveAuthority`、依据指纹）、内核结果 → `SubmitOutcome` / `RequestState` / `ClaimCloseState`。删除 `GatewayJournal`、`_opGate`、`_lock`、`ObserveAsync`、`Alarms`。`IMoveGateway` 接口不变，`DispatchCoordinator`、`BusinessBridge`、`KernelSession` 不用改。

## 5. 改动文件（均为现有文件，D4 除外）

- 内核：`Runtime\KernelApi.cs`、`Enums\Enums.cs`、`Models\Types.cs`、`Runtime\SiteRuntime.cs`、`Runtime\RequestTracker.cs`、`Runtime\RecoveryService.cs`、`Runtime\Ports\IKernelStore.cs`、`Models\KernelStoreModels.cs`、`Runtime\InMemory\InMemoryKernelStore.cs`、`Services\PersistentKernelStore.cs`、`Services\KernelPersistenceConverter.cs`、`Repositories\IKernelRuntimeRepository.cs`、`Services\KernelSessionFactory.cs`、`CommandHandlers\KernelManualCommandHandler.cs`、`Strategies\Execution\MoveGateway.cs`、`Strategies\Snapshot\StrategySnapshotBuilder.cs`（抽指纹规则）
- 基础设施：`RCS.Infrastructure.Repository\KernelRuntimeRepository.cs`、`AutoMapper.cs`；`move_request` 实体（已存在）

## 6. 分步与分工

| 步 | 内容 | 谁做 |
|---|---|---|
| S1 | 内核契约（D1/D2）+ 内存账本 + 第①③段准入 + 撤销 / 关闭 / 查询三条消息（先只接 InMemory 存储） | 主会话 |
| S2 | 持久化：存储接口、转换器、仓储、迁移脚本与实体 | sonnet 子代理（机械性），主会话审 |
| S3 | 恢复还原账本与 fence | 主会话 |
| S4 | 网关精简、`KernelSessionFactory`、人工移车入口 | 主会话 |
| S5 | 整解编译 + 验证（视 D6）+ sonnet 子代理做一次对照评审 | 子代理 + 主会话 |

每步完成即编译并在 `交接待办.md` 记进度。

## 7. 效率

- 准入 = 已有提交消息里的几次字典查找，不新增循环往返；去重不再额外取快照。
- 关闭认领从"1 次查询 + N 次取消消息"变成 1 条消息；只有 fence 一次同步落库。
- 账本写库全部异步，不占循环热路径；规划仍在线程池并行。
