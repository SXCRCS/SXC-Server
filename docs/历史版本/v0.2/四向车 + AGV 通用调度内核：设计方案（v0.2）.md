# 四向车 + AGV 通用调度内核：设计方案（v0.2）

> 只做**算法与调度内核**。设备协议、报文解析、PLC/网关、WMS/WCS 对接、Hangfire、前端、框架基础设施——交给同事。
> 本方案前置"禁止清单"——上一个项目踩过的坑，在设计层直接堵死；然后给出**车型无关、协议无关的核心抽象**，四向车是第一个实现，AGV 以插件接入。

---

## 目录与阅读路径

- **第 0 章 设计原则**：禁止清单、核心原则、单一真源详解（所有 bug 的根因）
- **第 1 章 架构总览**：分层结构、内核与适配层分界、两个端口、能力声明
- **第 2 章 场地模型**：SiteMap（配置）、MapSnapshot（不可变快照 + BuildId）、IVehicleAdapter、决策视角与并发
- **第 3 章 路径规划**：拍长、预约表、PathPlanner、路口端到端例子
- **第 4 章 资源租约**：时空锁、状态机、滑动窗口、四层安全防线、重启对账、人工处置
- **第 5 章 死锁模块**：WaitForGraph、预防优先、Victim 选择、停滞检测
- **第 6 章 状态机集中化**：指令/任务状态、迁移表、事件驱动
- **第 7 章 避让模块**：候选生成器、评分器、回放基准
- **第 8 章 策略模块**：派车、充电、换层、死锁策略
- **第 9 章 Orchestrator**：每车队列、幂等发送、Timer 收敛、指令下发（切段）
- **第 10 章 接口契约**：与同事的边界与单一真源归属
- **第 11 章 旧代码复用 / 淘汰清单**
- **第 12 章 分阶段落地**：M1~M7 里程碑
- **第 13~15 章**：可观测性、明确不做、后续
- **第 16 章 可扩展性评估**：五大升级方向与改动量
- **第 17 章 跨层统一搜索**：Z 维纳入 PathPlanner
- **第 18 章 修订记录**

**建议读法**：

| 你的目的         | 先读                                            | 再读                  |
| ---------------- | ----------------------------------------------- | --------------------- |
| 快速理解整体     | §1 架构总览 → §2.4 三层概念                     | §12 里程碑            |
| 要写代码         | §0 原则 → §2 场地 → §3 算路 → §4 租约 → §9 编排 | §5~§8 策略 → §10 契约 |
| 要和同事对齐边界 | §1.1~§1.3 分界 → §10 接口契约                   | §6 状态机             |
| 要规划演进       | §16 可扩展性 → §17 跨层搜索                     | §18 修订记录          |

---

## 0. 设计原则（先把坑堵上）

### 0.1 禁止清单（违反任何一条，直接回到设计阶段）

| 禁止                                                         | 旧项目代价                               | 本方案替代                                                   |
| ------------------------------------------------------------ | ---------------------------------------- | ------------------------------------------------------------ |
| 进程内静态锁（`SemaphoreSlim _global/_layer/_claim`）做跨拍互斥 | 多实例部署各自为政、重启后锁泄漏         | 统一持久化租约（见 §4）                                      |
| 算路时查库（每个点 `GetCellFromZXY` × N）                    | 一轮算路 DB 100+ 次，18 台车排队到秒级   | MapSnapshot 一次加载、按版本缓存（见 §2）                    |
| 搜索状态（G/F/Parent）存在共享节点上                         | 多车并行算路互相污染、不可重入           | Planner 内部独立搜索状态                                     |
| 写死场地尺寸/坐标/避让步数（35×30、8/11/20 步、12115）       | 换场地直接炸                             | SiteMap 按 SiteId 配置（见 §2）                              |
| 文本切字符串（remark `"路径上有其他车辆"` + `"车号："`）做业务输入 | 文案一改死锁检测失效、不可国际化         | 结构化 wait-for 记录（见 §5）                                |
| catch 空实现 + 暗状态（6、66、994）                          | 现场卡死无日志、重发链断在 status=6      | 显式状态机 + 迁移表 + 超时兜底（见 §6）                      |
| 避让评分硬编码系数（pathSteps*2、相向+200） + 无标定         | 调参全靠现场蹲                           | 参数化 + 回放基准（见 §7）                                   |
| Send 管线内 20+ 次分散查库（算路/查车/查任务/查货位）        | 一拍算完要 5–10s，吞吐打满前先超时       | 一次装载快照、热路径只读内存                                 |
| 避让/充电/换层混在派车 foreach 里                            | 改一处动四处、优先级打架                 | 各自独立策略模块，通过 ResourceLease 与 Planner 交互（见 §8） |
| "算出路就当成功"                                             | 路径中途被别人占 → 现场堵                | 搜索时带预约表 + 时空锁 Commit 兜底（见 §3/§4）              |
| 锁释放（TTL 到期）就当格子空了直接放行                       | 进程崩了 TTL 释放但车物理还在 → 撞车     | 放行永远以位置事件为准，租约释放仅当确认车已离开（见 §4.4）  |
| 换向/转向耗时写死在代价里（0.2 格），不纳入时间窗预测        | 慢车预约表失真 → 路口冲突漏判 → 拥堵死锁 | 动作耗时模型（`IVehicleAdapter.GetDuration`）+ 全局拍长（见 §2.1/§3.1） |
| 内核里出现协议概念（心跳 / Ack / 报文字段 / 厂家任务号）     | 换一个设备型号就要改调度代码             | 两个端口（Command/Event）+ 能力位，协议全在适配层（见 §1.1~§1.3） |

### 0.2 核心原则

1. **单一真源**（§0.3 展开详解，这是所有 bug 的根因与第一道护栏）
2. **车型无关的内核**：路径、资源、预约、调度策略、死锁检测都是 Pose/Resource 层面的，四向车（格点+四向）只是 `IVehicleAdapter` 的第一个实现，AGV 加进来不改内核一行。
3. **资源比路径先锁**：任何"要进某块区域"的意图，先登记预约（ResourceLease），再算路。搜索时看到的是"带预约表的地图"，不是"别人当前在哪"。
4. **并行优先**：同车串行（避免指令互斥），跨车并行（算路、避让、充电选车），层锁只保护真实共享资源（提升机、换层口）。
5. **预防 > 解除**：死锁靠资源有序申请 + 环路实时检测预防，解除只做最后兜底；避让靠预测性让路，不让它堵了再处理。
6. **可验证先于可上线**：设计里就留好回放入口——用旧现场数据固定算路/避让/死锁链做基准，任何改动先跑基准。
7. **物理占用 > 软件状态**：车停在格子上是物理事实，进程崩/断网/TTL 到期都不能"自动释放"租约——租约的唯一正常释放条件是**位置事件确认车已离开**。软件状态必须服从物理现实，反之会撞车。
8. **时空锁先于空间锁**：ResourceLease 的 Cell 租约是"格子 + 时间窗"的二维约束，同一格子不同时间窗可以有多条租约（路口场景天然支持），冲突判定是"时间窗重叠"，不是"格子是否被占"。
9. **通信不进内核**：内核只出入调度语义（`Route`、`TaskStatus`、`VehicleEvent`），不出现任何协议概念——没有"心跳"、没有"Ack"、没有字段名、没有厂家差异。协议解析、路径拆解、报文组装全部由适配层完成（见 §1.1~§1.3）。
10. **下发粒度 ≠ 锁定粒度**：Route 一次性交给适配层，适配层怎么拆段发送不影响内核的逐格时间窗预约。段长是 fail-safe 安全参数，不是资源占用参数（见 §9.4）。

### 0.3 单一真源详解——所有 bug 的根因

#### 0.3.1 什么是"单一真源"

**一句话**：系统里每一个可以被回答的"事实问题"，有且只有一个地方是"权威答案"，其他任何模块想知道答案，**只能**去问这个地方，**不能**自己算、不能自己拼、不能自己查库。

违反单一真源 = 同一个事实被 N 个模块各自维护/各自读各自拼 → N 份数据之间可能不一致 → 不一致的那一刻就是 bug。

#### 0.3.2 旧项目里 7 个典型的多源事实（带代码证据）

**案例 1："cell 当前谁占着"**

- 理论上一个事实，实际上被 5 个文件、30+ 处当"占用真相"读：
  - `WCS_CELL.run_status_rms`（货位表字段，`PLogicAlgorithm.cs` 里写死了 `curAllCell.Where(..., run_status_rms == 0)` 做避让候选过滤：`PLogicAlgorithm.cs:3037,3071,3122,3178` 等 20+ 处）
  - 车表 `current_cell` 字段（算路剔除"有车货位"：`AStar.cs:417`）
  - `locked_cell` 字符串从每台车所有指令里拼（`GetOneRmsLaterLockedCell`：`PLogicAlgorithm.cs:2114-2150`，死锁链检测用）
  - `cell_locked` 独立字段（CellLeaseService 尝试统一写这里）
- 三个"写"入口：
  - Schedule 侧 `CellLeaseService.LockCellsSortedAsync` 加锁 → 写 run_status_rms
  - Receive 侧 `AutoReceiveFourEventHandler_UpdateCellLocked` 解锁 → 写 run_status_rms
  - Finish 侧 `AutoFinishRmsinstructionsCommandHandler` 注释里写"释放时序靠后不是等上一条完事"（`AutoFinishRmsinstructionsCommandHandler.cs:427`）
- **坏掉的样子**：一台车正在移动，指令没完成但已前进了 3 格 → run_status_rms 还锁着起点、车表 current_cell 已变成中间格、下一条指令 locked_cell 拼到终点 → 三份互相打架。避让选车按 run_status_rms 过滤，看到起点还"占着"就跳过，错过 3 格外的真实避让点。

**案例 2："cell 当前锁了哪些格"**

- 事实被塞进了路径数据里：每条 `rms_instructions.locked_cell` 是一个分号分隔的字符串，记录"算这条路时要预锁哪些 cell"。
- 读取全靠拼串：`GetOneRmsLaterLockedCell`（`PLogicAlgorithm.cs:2114-2150`）把一台车所有指令的 locked_cell 按指令号升序拼起来，还要自己算 `instr.locked_cell.LastIndexOf(instr.end_cell)` 截断到终点前。
- **坏掉的样子**：指令 B 被取消、locked_cell 里还留着它的锁；或指令 C 重发了、locked_cell 被写了两遍。拼出来的 later_locked_cell 里既有废锁也有重复。避让过滤用这份列表就会"误杀"合法候选，死锁链检测用这份列表就会"看不到真实冲突"。

**案例 3："cell 元数据（类型/方向/同组）"**

- 40+ 处散落在 8 个文件里：
  - `com.GetCellFromZXY(cell_code)` → 走 CommonOption 内存字典（`BiRang.cs:505,779`、`PLogicAlgorithm.cs` 里十几处、`AutoDealSelectRmsCommandHandler.cs:206,224,308` 等）
  - `await cellCommonRepository.GetCellFromZXY(cell_code)` → 查库（`AStar.cs:194,209`、`AutoFinishRmsinstructionsCommandHandler.cs:288,386` 等）
- **坏掉的样子**：某条货位类型刚被管理员改成单向路（`GroupDirection` 改了），CommonOption 字典还没 reload → 内存版本认为可以双向，算出来的路会让车撞墙。A* 用查库版本算出来的路和 BiRang 用内存版本选出来的避让候选完全不匹配。

**案例 4："车当前位置"**

- 三个来源各自写：
  - PLC 帧到达 → 更新车表 `current_cell`
  - `VehicleRuntimeStore` 里有 TTL 热缓存
  - PLC 帧里的 `strCurrentCell` 原样留在 `instr.start_cell`
- 事件处理顺序曾是两个 Handler 同 `Index=40`（注释在 `AutoReceiveFourEventHandler_UpdateCellLocked.cs:29`），扇出顺序不定。
- **坏掉的样子**：收到 PLC 帧 A（cell X）→ 车表写 X，还没来得及 VehicleRuntimeStore 就收到帧 B（cell Y）→ 缓存写 Y → 调度器此刻从车表读到 X、从缓存读到 Y，避让策略按 X 算路径但车已经到 Y 了。

**案例 5："场地配置（避让步数/特殊点/充电位/地图尺寸）"**

- 散落 `com.GetDictValue("不能停车")`、`GetDictValue("出库物流线")`、`GetDictValue("AllChargingPositions")`、`GetDictValue("载货不能通行")`（字典驱动）+ 写死 `new AStarAlgorithmMapp(35, 30)`（`AStar.cs:164`）+ 写死避让步数 8/11/20（`BiRang.cs:540,570,615`）+ 写死货位组合 `"01-16-22;01-16-20;..."`（`RmsInstructionsScheduleCommandHandler.cs:3429`）。
- `AutoBettey.cs:169-174` 同一个地方读了两次字典键，"空闲车电量"那行 `TryParse` 用的是 `notWorkingBatteySetting`（低电量阈值）→ `idleWorkingBattey` 永远是 75，配置项"空闲车电量"完全失效。
- **坏掉的样子**：客户把场地从 35×30 改到 40×25，`new(35,30)` 写死的 AStarAlgorithmMapp 里第 36 列第 26 行以后全是 Wall；避让步数写死的 8/11/20 在新场地（轨道间距变了）不够用。配置项读错的那个 bug 潜伏了几个月才发现。

**案例 6："死锁链"**

- 输入来自指令 `remark` 文本：`remark.Split("车号：")[1].Split('。')[0]` 切出来一个车号（`PLogicAlgorithm.cs:2414-2433`）。
- **坏掉的样子**：remark 文案被同事改了（比如从 `"路径上有其他车辆，车号：12。"` 改成 `"被车 12 挡住了"`）→ `Split('车号：')` 失败 → `LockedPair` 列表为空 → `GetOneLockLianSimple` 返回空 → **死锁链直接检测不到**。这是纯文本协议 vs 结构化数据的根本矛盾。

**案例 7："指令发送状态"**

- 状态整数没有枚举、没有迁移表：`0/1/2/3/5/6/66/994` 各自是什么意思，全凭 Handler 里的 switch 注释。
- status=6 是重发后赋值（`RmsInstructionsScheduleCommandHandler.cs:4817`），但 switch 没有 case 6（`:482-522`），过滤又只排除 -1 和 999（`:392`）→ status=6 会被反复 Claim 但永远不处理。
- **坏掉的样子**：一台车重发 5 次后停在 status=6，这条指令永久占住队头 → 全局调度卡死。

#### 0.3.3 新设计里的真源表（每个事实一行，读/写/校验）

| 事实问题                                 | 真源（接口）                                        | 谁写它                                         | 谁读它                               | 版本/租约                                                    |
| ---------------------------------------- | --------------------------------------------------- | ---------------------------------------------- | ------------------------------------ | ------------------------------------------------------------ |
| cell 类型/方向/组/特殊标记               | `IMapProvider.LoadLayer` → `MapSnapshot`            | 同事维护 SiteMap/货位表，加载时构造快照        | 所有算路/避让/策略模块               | 每次货位元数据变更 +1，快照带 Version                        |
| cell 当前是否被某车实际占据（物理位置）  | `IVehicleStateStore`                                | 位置事件（适配层上报，语义=最后确认格）        | `IVehicleAdapter.CanEnterPose`       | 内存 TTL；版本号每次 Publish +1                              |
| cell 当前是否被预约（算出路后先锁）      | `ResourceLease`                                     | `PathPlanner.Plan` 采纳后 Orchestrator Acquire | `ReservationTable.IsFree` + 死锁扫描 | 持久化 Redis/DB，带 Owner/时间窗/状态；**不自动释放**        |
| 全局资源（提升机/换层口/充电位）是否可用 | `ResourceLease`                                     | 同上                                           | `Route.Needs` Acquire 前检查         | 同上                                                         |
| 车当前状态（位置/电量/故障/载货）        | `IVehicleStateStore`                                | 位置事件 + Telemetry/Faulted/Offline 事件      | Orchestrator、Policy                 | 内存 TTL                                                     |
| 车被分配了什么任务                       | `TaskStore.GetTasksByRms`                           | DispatchPolicy 认领 → 写入                     | Orchestrator、Policy                 | 乐观版本号，claim 用 `UPDATE ... WHERE status=New AND version=...` |
| 任务状态（New/Running/Completed/...）    | `TaskStore`                                         | 显式迁移（Orchestrator + 状态机）              | 所有地方                             | 状态机迁移表校验，非法迁移拒绝                               |
| 指令状态（New/Sent/Acked/...）           | `TaskStore`                                         | 显式迁移                                       | 所有地方                             | 同上                                                         |
| 一条 Route 的锁集合                      | `Route.Reservations`                                | `PathPlanner.Plan` 输出                        | Orchestrator Acquire 用              | 由 Route 构造时一次性产出，不事后拼                          |
| 死锁链（wait-for 图）                    | `WaitForGraph`                                      | ResourceLease 的 Add/Release 事件              | DeadlockPolicy                       | 内存实时维护，不自造                                         |
| 场地尺寸/避让半径/充电参数               | `SiteMap`（通过 `IConfigProvider.GetSiteMap` 加载） | 同事维护配置                                   | Policy + IVehicleAdapter             | SiteId 隔离，变更后整体 reload                               |
| 设备上行事件内容                         | `IVehicleEventPort`（事件订阅）                     | 适配层（解析报文/心跳并归一）                  | Orchestrator.OnProgress              | 事件本身                                                     |

#### 0.3.4 "读之前先问它"的具体约束

> **任何模块想知道上面表里的任何事实，必须通过真源接口读，不允许绕开。** 以下红线不可逾越：

1. ❌ **禁止直接查 `WCS_CELL` 表读 cell 元数据或 run_status_rms** → 必须走 `MapSnapshot` 或 `ResourceLease`。`GetAllCurCell`、`cellCommonRepository.GetCellFromZXY` 在调度内核中全部删除调用路径。
2. ❌ **禁止直接查 `rms_instructions.locked_cell` 字符串拼锁状态** → 锁状态只能从 `ResourceLease` 或 `Route.Reservations` 读。`GetOneRmsLaterLockedCell` 淘汰。
3. ❌ **禁止从 remark 文本切任何结构化数据** → 死锁、避让、其他状态判断一律走专门的接口返回结构化结果。
4. ❌ **禁止从多个来源交叉验证（"我看看车表和缓存是不是一致"）** → 如果发现"我在不同地方读到不同答案"，说明其中一个不是真源，删掉那个调用。
5. ❌ **禁止写 ResourceLease 之外的地方去改 run_status_rms / cell_locked / 任何锁相关字段** → 加锁解锁只通过 ResourceLease；它内部可以协调多个表字段，但外部不能绕过。
6. ❌ **禁止把 SiteMap/场地配置硬编码进内核文件** → 所有常量（避让步数、地图尺寸、特殊点坐标）必须从 `SiteMap` 或 ConfigProvider 读。
7. ❌ **禁止在 Handler 里同时查多个来源然后手动合并**（"从 A 读起点、从 B 读终点、拼一下"）→ 必须有一个地方已经把事实聚合好再给你。

#### 0.3.5 实现要点（真源怎么做到单一）

**1. 构造后不可变 + 版本号**

`MapSnapshot` 构造时一次性加载整层货位，填到 `CellMeta[]` 里后就 `readonly`。字段里有 `Version`（货位数据版本号，每次 SiteMap/货位表变更 +1）。任何模块拿到 MapSnapshot 后用它算路，**绝对不会**被另一个算路调用中途改写——这就是"不可变"的意义。

同样，`Route` 也是 record，构造时 `Reservations` 就固定了，不允许事后加 cell 进去。

**2. 租约 + TTL + 幂等**

`ResourceLease` 每次 Acquire 生成唯一 LeaseId，写入 Redis/DB。TTL 默认 30s，Orchestrator 周期性 Renew。释放时用 LeaseId 精确删除——即使这条 Route 已经取消，释放 LeaseId 不存在也返回成功（幂等）。

**3. 事件驱动替代轮询**

车态变更 → PLC 网关 Publish 事件 → `IVehicleStateStore` 更新 → 订阅者（Orchestrator、DeadlockPolicy）收到。轮询只留给"超时检查"，且扫描范围是"有超时嫌疑的那几条指令"，不是全表。

**4. 乐观 Claim + 迁移校验**

`TaskStore.Claim(taskId)` 实现为 `UPDATE RMS_TASKS SET status=Selected, version=version+1 WHERE task_no=@taskNo AND status=New AND version=@currentVersion`。受影响行 = 1 → claim 成功；= 0 → 被别人抢走了。指令状态迁移也类似，`InstructionStateMachine.Transition` 返回 "允许/拒绝"，Store 执行时带迁移校验。

**5. 版本号 vs 时间戳**

地图用 **版本号**（每次元数据变更 +1），因为"变更频率低、一致性要求高"。车态用 **时间戳 + TTL**（每帧更新、事件驱动、可容忍短暂过期）。两种都不用直接查库比对，都是"我拿到的版本/时间戳比我上次新" → 用它。

**6. 调试时的"多源快照"**

开发期可以临时加一个 `ConsistencyChecker`：每次算路前/后，它把"我读到的版本号、车态时间戳、ResourceLease 当前持有者"都打一条结构化日志（JSON）。现场如果有"我读到 X，别人读到 Y"的怀疑，先看这条日志确认是不是真的多源了——这一步帮你快速定位哪个调用绕开了真源。

#### 0.3.6 验证标准（你和同事对齐时的检查清单）

- [ ] §0.3.3 真源表里每一行，你能说出"谁写它、谁读它、用什么机制保证单一"。
- [ ] 调度内核里（你负责的代码）没有任何 `SELECT * FROM WCS_CELL` / `run_status_rms` / `GetCellFromZXY(cell_code)` 的调用。
- [ ] 没有任何地方从 `locked_cell` 字符串拼锁状态。
- [ ] 没有任何地方从 remark 文本切结构化数据。
- [ ] 所有场地常量（避让步数、地图尺寸、特殊点）都从 SiteMap 或 ConfigProvider 读，代码里 grep 不到数字硬编码。
- [ ] ResourceLease 是唯一能写锁相关字段的模块。
- [ ] 状态迁移都过 `InstructionStateMachine.Transition` / `TaskStateMachine.Transition`，没有 `instr.status = 6` 这种直接赋值。
- [ ] Orchestrator 的 Plan → Lease → Send → Ack → Completed 链上，任何一步失败都会释放已持有的所有租约（`Route.Reservations` 整条清，不留废锁）。

---

## 1. 架构总览

```
┌─────────────────────────────────────────────────────────┐
│            外部依赖（同事负责，你只依赖接口）         │
│  IMapProvider  IVehicleStateProvider  ITaskStore         │
│  IResourceStore  IConfigProvider                         │
│  IVehicleCommandPort  IVehicleEventPort                  │
│  IMetrics  IClock                                        │
└─────────────────────────────────────────────────────────┘
               ▲                     ▲
               │                     │
┌──────────────┴─────────────────────┴─────────────────────┐
│                    调度内核（你负责）                       │
│                                                          │
│  ┌─ 策略层 Policy ─────────────────────────────────────┐ │
│  │  DispatchPolicy  RoutingPolicy  EvasionPolicy      │ │
│  │  ChargingPolicy  ChangeLayerPolicy  DeadlockPolicy │ │
│  └─────────────────────┬───────────────────────────────┘ │
│                        ▲                                 │
│  ┌─ 协调层 Orchestrator ───────────────────────────────┐ │
│  │  每车队列 + 批量认领 + 幂等发送 + 失败回滚         │ │
│  └──────┬──────────┬──────────┬──────────┬───────────┘ │
│         ▼          ▼          ▼          ▼              │
│  ┌─ 内核 ─────────────────────────────────────────────┐ │
│  │  PathPlanner  ResourceLease  DeadlockDetector     │ │
│  │  ReservationTable  WaitForGraph                   │ │
│  └──────┬──────────┬──────────┬──────────┬───────────┘ │
│         ▼          ▼          ▼          ▼              │
│  ┌─ 核心抽象 ─────────────────────────────────────────┐ │
│  │  Pose  Resource  Route  Reservation  WaitFor      │ │
│  │  IVehicleAdapter  (四向车 / AGV / 差速 …)          │ │
│  └───────────────────────────────────────────────────┘ │
└─────────────────────────────────────────────────────────┘
```

**数据流向（单一真源验证）**：

- 地图事实 → `IMapProvider` → `MapSnapshot`（不可变、带版本号）
- 车态事实 → `IVehicleStateProvider` → `VehicleStateStore`（内存、TTL、版本号）
- 锁事实 → `IResourceStore` → `ResourceLease`（持久化）
- 任务事实 → `ITaskStore`（原子 Claim 必须在 Provider 内完成）
- 下行命令 → `IVehicleCommandPort`（内核只交 `Route`，拆解/发送归适配层）
- 上行事件 → `IVehicleEventPort`（适配层把心跳/报文归一为内核语义事件）
- 时钟 → `IClock`（注入，便于仿真）

**四向车适配层**：在 `IVehicleAdapter` 之上，提供格点邻居生成、四方向转弯代价、子母轨判定、跳轨候选生成。AGV 用另一个 Adapter，连续坐标 + 任意朝向 + 车体尺寸避障。

### 1.1 内核与适配层的职责分界（通信不进入内核）

一句话：**内核只认调度语义，不认协议。**

| 职责                                    | 调度内核（你） | 适配层 / 框架（同事） |
| --------------------------------------- | -------------- | --------------------- |
| 算路、时间窗、预约、死锁、策略          | ✅              | ❌                     |
| `Route` 的语义与覆盖式重发              | ✅              | 按收到的 `Route` 执行 |
| 路径拆解（整条 / 分段 / 仅起终点）      | ❌              | ✅ 按厂家能力          |
| 段间发送时机、段长、预下发              | ❌              | ✅                     |
| 心跳/报文解析、任务状态归一             | ❌              | ✅ 归一成内核枚举      |
| 位置事件发布（频率与"最后确认"语义）    | 消费           | ✅ 生产                |
| `KernelTaskStatus` 枚举定义             | ✅              | 按厂家状态映射        |
| 掉线/故障的原始判定（几秒没心跳算掉线） | 消费事件       | ✅ 判定并发布事件      |
| 故障隔离、租约 Suspect 转移、重派       | ✅              | ❌                     |
| 拍长 `TickMs`                           | 消费（约束）   | 配置落库              |

**边界的两条判定规则**：

1. **"协议知识"归适配层**：报文格式、字段、心跳周期、厂家状态码、路程序列支持与否。
2. **"调度知识"归内核**：这条事件意味着什么（任务完成要回收、掉线要转 Suspect、位置变了要校正时间窗）。

### 1.2 两个端口：下行命令 / 上行事件

内核对外只有这两个端口，中间层随便换协议、换厂家，内核不动：

```csharp
// ============ 下行：内核 → 适配层（只有两个命令）============
public interface IVehicleCommandPort
{
    /// 覆盖式下发：新 Route 替换该车当前 Route（含一个内核生成的 RouteId）
    /// 怎么拆、拆几段、用什么报文 —— 适配层的事，内核不管
    Task DispatchRouteAsync(int rmsId, Route route, CancellationToken ct);

    /// 取消当前 Route（立即停 / 走完当前段再停，由参数区分）
    Task CancelRouteAsync(int rmsId, CancelMode mode, CancellationToken ct);
}

// ============ 上行：适配层 → 内核（四种语义事件）============
public interface IVehicleEventPort
{
    event Action<VehiclePositionChanged> PositionChanged;
    //  { RmsId, LastConfirmedCell, Heading?, UtcAt } —— 注意是"最后确认"，不是"实时"

    event Action<VehicleTaskProgress>    TaskProgress;
    //  { RmsId, RouteId, KernelTaskStatus } —— 厂家状态已归一

    event Action<VehicleFaulted>         Faulted;   // 车还在但行为异常
    event Action<VehicleOffline>         Offline;   // 失联

    event Action<VehicleTelemetry>       Telemetry; // 电量等
}
```

**三个关键设计点**：

1. **`Route` 是内核唯一的执行物**。内核算完完整 Route（cell 序列 + 逐格时间窗 + Needs）一次性交给适配层，之后不再参与拆解与发送。
2. **覆盖式语义解决重算**。内核检测到冲突需要改路时，不追问适配层"你拆到第几段了"，直接再次 `DispatchRouteAsync(新 Route)` 覆盖。旧段怎么作废是适配层的事。
3. **`RouteId` 是关联键**。内核每次下发带 `RouteId`，上行 `TaskProgress` 带回它——适配层负责把厂家任务号映射成 `RouteId`，内核靠它判断"车回报的是哪条路"。

**`KernelTaskStatus` 由内核定义**（`Accepted / Executing / Completed / Failed / Rejected / Unknown`），适配层负责映射厂家状态码；对"长期停在未接收"的情况，适配层可超时映射为 `Rejected`，内核据此重派。

### 1.3 能力声明：车型行为差异，不是协议差异

有两件事看起来像"协议"，实际是**车型/设备的行为差异**，必须建模为能力位，因为内核的算法要按能力分支：

```csharp
[Flags]
public enum RoutingCapability
{
    FollowsPrescribedRoute = 1,   // 车按内核下发的 cell 序列走（四向车恒为此形态）
    AutonomousRouting      = 2,   // 车收到起终点后自主选路（未来部分 AGV）
}

[Flags]
public enum DeviceCapabilities
{
    SegmentQueue = 2,             // 车在走当前段时可预收下一段（消除段间停顿）
    InstantStop  = 4,             // 支持"立即停"（否则只能走完当前段）
}
```

四向车：`FollowsPrescribedRoute`，不具备自主选路。**路径归属决定时空预约的效力**：

| 能力                     | PathPlanner 输出                 | 时间窗预约                     | 执行期冲突处理                             |
| ------------------------ | -------------------------------- | ------------------------------ | ------------------------------------------ |
| `FollowsPrescribedRoute` | 完整 Route + 逐格时间窗          | **硬约束**（时空锁全套生效）   | 规划期消解 + 覆盖式重发                    |
| `AutonomousRouting`      | Route 仅用于代价估计与可行性判定 | **软估计**（只锁起终点与瓶颈） | 反应式：按位置事件检测偏航 → Cancel + 重派 |

能力位挂在 `IVehicleAdapter` 上（详见 §2.3），和 Turn90=5s、Footprint 是同一层级的车型属性——**这是内核策略分支的依据，不是协议信息的泄漏**。

---

## 2. 场地模型 SiteMap + MapSnapshot

### 2.1 SiteMap（可变、低频）

```csharp
public class SiteMap {
    public Guid SiteId { get; init; }
    public int Width { get; init; }    // max x
    public int Height { get; init; }    // max y
    public int LayerCount { get; init; }

    // ===== 新增：全局时间模型 =====
    public int TickMs { get; init; }        // 拍长（毫秒），推荐取"最小动作耗时的 1/2 ~ 1 倍"
                                            // 所有预约表/Route/租约的时间窗都用这个拍长索引
    public List<VehicleModel> VehicleModels { get; init; }  // 按厂家型号的动作耗时表

    public List<Region> Regions { get; init; }        // 出库口 / 入库口 / 避让区 / 充电区 / 安全区 …
    public List<SpecialPoint> SpecialPoints { get; init; }  // 跳轨点 / 单向路 / 不能停车 / 小黑屋 …
    public List<ChargingStation> ChargingStations { get; init; }
    public List<Elevator> Elevators { get; init; }
    public EvasionConfig EvasionConfig { get; init; }  // 母轨搜索半径、候选降级链、最大步数 …
}
```

**VehicleModel（动作耗时配置，按厂家型号）**：

```yaml
# SiteMap 里的 VehicleModels 段（每个厂家型号一份）
VehicleModels:
  - ModelId: "SXC-4W-V2"        # 四向车某型号
    Kind: FourWay
    Durations:                  # 单位秒，最终会按 TickMs 取整到拍数
      MoveStraight_Empty: 1.8
      MoveStraight_Loaded: 2.2
      Turn90: 5.0               # ← 四向车纵横轨切换，顶升+换向轮系动作，耗时远大于直行
      PickUp: 3.5
      DropOff: 3.5
      ChangeLayer: 12.0
      WaitPerTick: 1.0          # 原地等待一拍的等效"耗时"（用于搜索代价，纯偏好，非物理意义）
  - ModelId: "AGV-XX-300"
    Kind: AGV
    Durations:
      MoveStraight_Empty: 1.5
      MoveStraight_Loaded: 2.0
      Turn90: 2.0               # ← 舵轮 AGV 转向快得多
      PickUp: 4.0
      DropOff: 4.0
      Turn180: 3.5              # ← AGV 可能有原地掉头，四向车不需要这个动作
```

**单车 TimingMultiplier（存在设备表 RMS_VEHICLES，默认 1.0）**：

同一型号的车可能有个体差异（齿轮磨损、润滑不足、电机老化 → 整体变慢），用**单一百分比倍率**覆盖，运维只调一个数：

```yaml
# 设备表字段（每个车一份）
Vehicles:
  - RmsId: 1
    ModelId: "SXC-4W-V2"
    TimingMultiplier: 1.0       # 健康车：直行 2拍，换向 5拍
  - RmsId: 7
    ModelId: "SXC-4W-V2"
    TimingMultiplier: 1.5       # 齿轮磨损：直行 ceil(2×1.5)=3拍，换向 ceil(5×1.5)=8拍
  - RmsId: 12
    ModelId: "SXC-4W-V2"
    TimingMultiplier: 0.9       # 新齿轮：直行 ceil(2×0.9)=1拍，换向 ceil(5×0.9)=4拍
```

**耗时计算公式**（全链路唯一真源）：

```
动作耗时（拍数）= ceil(型号基础耗时秒数 × 单车倍率 × 1000 / 全局 TickMs)
```

例：`Turn90 = 5.0s × 1.5 × 1000 / 1000ms = 7.5 → ceil = 8拍`（慢车换向 8 拍）

**三层继承链**：全局拍长（统一精度）→ 型号基础耗时（所有同型号默认值）→ 单车倍率（个体差异覆盖，可选动作级覆盖字典 `ActionOverrides` 预留但默认不用）。

**单一真源**：`TickMs` 只存在 SiteMap 里；`VehicleModel.Durations` 只存在 SiteMap 里；`TimingMultiplier` 只存在设备表里。任何模块想知道"这台车直行几拍"，**必须**走 `IVehicleAdapter.GetDuration(MoveAction)`，不允许自己查表算。

### 2.2 MapSnapshot（不可变、高频）

```csharp
public sealed record MapSnapshot(
    Guid SiteId,
    int Layer,
    long BuildId,              // 关键！整体 BuildId，不是 per-cell 版本号
    DateTime LoadedAtUtc,
    int Width,
    int Height,
    IReadOnlyList<CellMeta> Cells)
{
    public int Index(int x, int y) => y * Width + x;
    public CellMeta At(int x, int y) => Cells[Index(x, y)];
    public CellMeta ByCode(string cellCode) => _codeIndex[cellCode];
    public List<int> NeighborIndices(int idx);   // 四向邻接（方向位已裁剪）
    public bool CanEnter(int idx, bool loaded);   // 空车 / 满载 不同判定
    // HasNeighbor / IsEdge / ...
}

public readonly record struct CellMeta(
    int X, int Y,
    CellType Type,
    int FZ,
    DirectionMask AllowedDirs,    // RLUD 位域，单向路在这里裁剪（构造时一次性处理）
    bool HasGoods,
    string GroupCode,
    ImmutableDictionary<string, CellSpecialTag> SpecialTags,  // 跳轨点 / 不能停车 / 出库口 / 小黑屋 …
    bool IsEdge);
```

#### 2.2.1 BuildId 语义（整体，不是 per-cell）

**MapSnapshot 只有整体 BuildId，没有 per-cell 版本号。** 理由：

1. 算路需要**整张地图在同一时刻的一致视图**，不是"有的 cell 是新版本有的是旧版本"。半新半旧 → 算出来的路基于不一致假设 → 旧项目里"算出来的路明明通，车过去就被挡"的根因之一。
2. 任何变化（cell 类型改了 / hasGoods 变了 / 特殊点变了）→ **整体重建**一张新快照，`Interlocked.Increment` 把 BuildId +1。整层 600–10000 个 cell 的一次性构造是毫秒级，成本远低于 per-cell 版本号 + 多处判断版本的复杂度。
3. 就地改值 = 破坏不可变性。另一个算路调用正拿着旧引用算到一半，进来一个线程把第 3 行第 5 列的 hasGoods 改了 → 它看到的是半新半旧的地图 → bug。
4. BuildId 语义单一：**"这张快照是 SiteMap 第 N 次重建出来的"**。不像 Electron 某个同步系统里 version 一会儿代表云端镜像、一会儿代表本地变更计数（见 §0.3.5 经验映射）。

**CellMeta 的"版本号"就是它所属的 MapSnapshot.BuildId**。要验证 `CellMeta[5].HasGoods` 是不是最新的，**只需要验证你手里的 snapshot 是不是最新的**，不需要再问 CellMeta。

#### 2.2.2 MapSnapshotCache（单一真源的唯一入口）

```csharp
public sealed class MapSnapshotCache(
    IMapProvider mapProvider,
    ILogger<MapSnapshotCache> logger)
{
    // 进程内缓存：Layer → 最新快照引用
    private readonly ConcurrentDictionary<int, MapSnapshot> _cache = new();
    private readonly ConcurrentDictionary<int, long> _buildIds = new();

    // 生产代码里 99% 的调用：拿最新快照引用
    public MapSnapshot Get(int layer)
        => _cache.TryGetValue(layer, out var snap)
            ? snap
            : throw new InvalidOperationException($"MapSnapshot 未加载 layer={layer}");

    // 回放/仿真：精确版本号（开发期用，生产不用）
    public MapSnapshot GetByBuildId(int layer, long exactBuildId);

    // 防御性：确保缓存不太旧（异常恢复用）
    public bool TryGet(int layer, long minBuildId, out MapSnapshot snap);

    // 重建（全量，毫秒级）
    public async Task<MapSnapshot> RebuildAsync(int layer, CancellationToken ct = default)
    {
        var cells = await mapProvider.LoadLayerAsync(layer, ct);
        var siteMap = await mapProvider.GetSiteMapAsync(layer.GetSiteId());
        var buildId = Interlocked.Increment(ref _buildIds.GetOrAdd(layer, _ => 0));
        var snapshot = new MapSnapshot(
            siteMap.SiteId, layer, buildId, DateTime.UtcNow,
            siteMap.Width, siteMap.Height,
            BuildCellMetaArray(cells, siteMap));  // 一次性构造，之后 readonly
        _cache[layer] = snapshot;                    // 原子替换
        return snapshot;
    }

    // 增量重建（后续优化，默认全量）
    // 只刷变更过的 cell，其他 cell 直接引用旧快照的值（因为旧快照 readonly，安全）
    public async Task<MapSnapshot> IncrementalRebuildAsync(int layer, IReadOnlyList<int> changedIndices);
}
```

**Cache 内部维护 + 外部只读**：`_cache[layer]` 的替换是 `Interlocked` 原子操作。外部模块拿到 `MapSnapshot` 引用后，不管期间 BuildId 涨不涨，这个引用始终指向**构造时那张**快照——不会被半道改写。

#### 2.2.3 SiteMapChanged 事件（谁触发重建）

MapSnapshot **不主动轮询**谁变了，而是**业务层主动告诉它**。事件契约（稳定，不允许随意改字段）：

```csharp
public sealed record SiteMapChangedEvent(
    Guid SiteId,
    int Layer,
    SiteMapChangeReason Reason,
    IReadOnlyList<int> ChangedCellIndices);

public enum SiteMapChangeReason {
    CellHasGoodsChanged,   // 入库/取货/移库
    MetadataChanged,       // 管理员改了 cell_type / GroupDirection
    SpecialTagChanged,     // 管理员改了不能停车/跳轨点
    FullReload             // 运维手工触发
}
```

**谁发这个事件？** 业务层（同事的代码）。比如入库成功后：

```csharp
// 同事的业务代码（入库任务完成处理）
await wcsRepository.UpdateCellStatusAync(cellCode, hasGoods: true);
await eventBus.PublishAsync(new SiteMapChangedEvent(
    SiteId: site.Id,
    Layer: cellCode.GetLayer(),
    Reason: SiteMapChangeReason.CellHasGoodsChanged,
    ChangedCellIndices: [ snapshot.Index(cellCode) ]));

// MapSnapshotCache 订阅到事件后 RebuildAsync → BuildId +1
```

**这是 §0.3 "单一真源"的体现**：业务层是"有货无货"的真源，它负责更新 WCS_CELL 并通知 MapSnapshotCache；MapSnapshotCache 是"地图视图"的真源，负责重建快照并暴露出去。外部不需要自己去查 WCS_CELL 比对。

#### 2.2.4 端到端例子：入库触发有货变化

```
时间线 ──────────────────────────────────────────────────────────────────────────►

T1  MapSnapshotCache.Build(层 01) → BuildId=100
    ├── 600 个 cell 一次性加载
    ├── CellMeta[0].HasGoods=false  (A 货位空)
    └── CellMeta[1].HasGoods=false  (B 货位空)

T2  Orchestrator(车 5) 算路
    ├── cache.Get(01) → snapshotRef@BuildId=100（只读引用）
    ├── PathPlanner 在 snapshotRef@100 上搜索
    │   → CellMeta[0].HasGoods=false → 可以走进去
    │   → 输出 Route + Reservations[A, 站台, ...]
    └── ResourceLease.Acquire(route.Reservations) → 成功

T3  位置事件：车 5 到达 A 货位，触发卸货
    ├── 业务层执行卸货 → WCS_CELL UPDATE A.has_goods → true
    ├── 业务层发 SiteMapChanged(层 01, CellHasGoodsChanged, [0])
    ├── MapSnapshotCache.RebuildAsync(层 01)
    │   → BuildId = 101
    │   → snapshotRef@101.CellMeta[0].HasGoods=true
    │   → 原子替换 _cache[01] = snapshotRef@101
    │   → 旧 snapshotRef@100 没人引用了 → GC
    └── （车 5 拿着 snapshotRef@100 算出来的 Route 已经固定，不受影响）

T4  Orchestrator(车 7) 算路
    ├── cache.Get(01) → snapshotRef@BuildId=101（最新）
    ├── PathPlanner 在 snapshotRef@101 上搜索
    │   → CellMeta[0].HasGoods=true → 满载车不能走 A 货位，自动绕开
    └── ResourceLease.Acquire(...) → 成功
```

**重点**：

- T2 的车 5 拿着 snapshotRef@100 算路 → 算完 Route 固定 → ResourceLease 锁 Route.Reservations。期间 BuildId 涨到 101 它不感知、也不需要感知——它的决策是基于 BuildId=100 的事实做出的，锁的是 cell，不是 BuildId。
- T4 的车 7 算路时拿的是 BuildId=101，**从头到尾看到的所有 cell 都是同一张快照里的值**。A 货位 hasGoods=true 是 101 里的事实，它周边的 cell 类型、方向、同组关系也都是 101 里的事实。不会出现"A 是新版本但它右边的 cell 类型还是旧版本"。

#### 2.2.5 全量 vs 增量重建

**默认全量**：每次 RebuildAsync 都调 `mapProvider.LoadLayerAsync(layer)` 拿最新数据，构造新数组，BuildId +1。600–10000 cell 毫秒级，逻辑最简单。

**增量是后续优化**：如果场地 10 万+ cell 全量重建成了瓶颈，再做增量。增量的正确做法：拿到当前最新快照 → 只刷新变化的 cell → 其他 cell 引用旧快照的值（因为旧快照 readonly，安全）→ BuildId +1。

**增量的坑**：`newCells[idx] = Convert(cell, old.Cells[idx])` 必须确保 Convert 不漏字段（比如 type 刷新了但 SpecialTags 忘了带）。所以增量上线前先保证全量重建稳定跑一段时间。

#### 2.2.6 版本号什么时候显式使用

生产代码 99% 的调用只用 `cache.Get(layer)` 拿最新快照引用，**不比较 BuildId**。BuildId 显式使用只在两个场景：

| 场景           | API                                   | 为什么                                                       | 常见度   |
| -------------- | ------------------------------------- | ------------------------------------------------------------ | -------- |
| 回放/仿真      | `GetByBuildId(layer, exactBuildId)`   | 基准数据里 BuildId=104 就是 104，精确匹配才有意义；`minBuildId` 不够精确 | 开发期用 |
| 防御性刷新兜底 | `TryGet(layer, minBuildId, out snap)` | 检查缓存有没有停在旧版本（异常恢复）                         | 极罕见   |

**为什么正常算路不比较 BuildId？** 因为算完 Route 后要去 ResourceLease.Acquire——那才是真正的锁入口。算路中途感知变化然后重算，成本远高于"算完直接去 Acquire，失败了重算"。

**经验映射**（来自 Electron 同步系统版本号语义漂移教训）：

- ✅ 我们：BuildId 语义固定 = SiteMap 第 N 次重建，只有 MapSnapshotCache.RebuildAsync 一处生成
- ✅ 我们：事件字段固定（SiteMapChanged 只发 SiteId/Layer/Reason/ChangedIndices），外部不能绕过
- ❌ 旧 Electron 坑：version 一会儿当云端镜像、一会儿当本地变更计数；多处各自生成 Date.now()

### 2.3 IVehicleAdapter（车型无关的钩子）

```csharp
public interface IVehicleAdapter {
    VehicleKind Kind { get; }  // FourWay / AGV / Differential / Lift …

    // ===== 能力声明（车型行为差异，决定内核策略分支，见 §1.3）=====
    RoutingCapability Routing { get; }          // 四向车 = FollowsPrescribedRoute
    DeviceCapabilities Devices { get; }         // 是否支持段队列预下发 / 立即停

    // ===== 动作枚举（车型决定自己有哪些动作）=====
    // 四向车：MoveStraight / Turn90 / PickUp / DropOff / ChangeLayer
    // AGV：MoveStraight / Turn90 / Turn180 / PickUp / DropOff（没有 ChangeLayer 或实现不同）
    MoveAction PlanMove(Pose from, Pose to);            // 给定起止 Pose，决定是什么动作
    TimeSpan GetDuration(MoveAction action);            // 这个动作耗时多少（秒，已乘 TimingMultiplier）
    double ActionCost(MoveAction action);               // = GetDuration(action).TotalSeconds —— Cost = Duration
                                                        // 想表达"避开拥堵区"等偏好，用乘法系数：Cost = Duration × 区域惩罚系数
                                                        // 时长是底数，系数是偏好，两套东西分开

    // ===== 搜索钩子 =====
    IEnumerable<MoveOption> Expand(MapSnapshot map, ReservationTable rt, Pose pose, Pose? goal);
    bool CanEnterPose(MapSnapshot map, Pose pose, bool loaded);
    IEnumerable<Pose> GenerateEvasionCandidates(MapSnapshot map, Pose pose, SiteMap site);

    // ===== 占用范围（运动中车的滑动窗口租约用）=====
    IReadOnlyList<(int CellIdx, Direction Dir)> Footprint(Pose pose);  // 车在这个 Pose 时物理覆盖哪些格
}

public enum MoveAction {
    MoveStraight_Empty, MoveStraight_Loaded,
    Turn90, Turn180,
    PickUp, DropOff,
    ChangeLayer, Wait
}

public record MoveOption(Pose Next, double Cost, Resource[] Needs, MoveAction Action);
```

**四向车实现**：

- `PlanMove`：四方向邻居判断方向变化 → 直行 / Turn90；原地换向（格点内）→ Turn90；到达装卸位 → PickUp/DropOff。
- `Footprint`：直行中占 {当前格, 前进方向下一格}（滑动窗口）；换向后只占 {当前格}。
- `GenerateEvasionCandidates`：母轨原点搜索 + 上下货位候选 + 跳轨降级（`BiRang.GetHaveTaskRmsEvasionRoad*` 的归宿）。
- `CanEnterPose`：满载不能进有货货位 / 预约中的货位，空车可以进所有 Road。
- `GetDuration`：从 `SiteMap.VehicleModels` 按 ModelId 拿基础耗时 × 单车 `TimingMultiplier` → `ceil` 到拍数 → 换算回秒。
- 能力：`Routing = FollowsPrescribedRoute`（只按内核下发的 cell 序列走，不自主选路）；`Devices` 视对接设备而定（能否预收下一段见 §9.4）。

**AGV 实现**：

- `PlanMove`：沿 lane path 前进采样；转弯看舵轮/差速是否允许；有无 Turn180 原地掉头取决于车型。
- `Footprint`：AGV 可能有包络半径，转向时车身扫出当前格 → 占多格（四向车阶段先不处理，接口预留）。
- `CanEnterPose`：满载受货区类型限制，空车同。

**为什么删除旧 `TurnCost(Direction, Direction)` 和 0.2 魔法数**：

- 旧 0.2 是"搜索偏好权重"，单位是"格"。但四向车换向实际要 5 秒（直行 2 秒），**物理时间差距 2.5 倍**，0.2 根本表达不了。
- 新设计里 `ActionCost = Duration`（Cost = 耗时秒数），想表达"偏好"用乘法系数（比如避让评分里 `PathSteps × 1.0`、`Congestion × 2.0`），时长是底数，偏好是系数，两套东西不混。
- 不同型号的车（四向换向 5 秒 vs AGV 转向 2 秒）、同型号的快车/慢车（倍率 0.9 vs 1.5），**Cost 自动跟着变**，不需要为每种车硬编码一套代价表。

### 2.4 决策视角与并发模型（BuildId 在这里分道扬镳）

#### 2.4.1 三层概念

四向车调度分**三个层次**，BuildId（MapSnapshot 版本号）在层次 2 和层次 3 的使用方式完全不同：

```
层次 1：WMS 下发业务任务（入库/出库/移库/回库）
         │
         ▼
层次 2：【批量派车 DispatchPolicy】
         "这批新任务，谁去干？"
         从 N 台空闲车里选 M 台分配给 M 个新任务
         → 所有候选车必须基于同一张地图快照决策（同 BuildId）
         → 候选车之间是竞争关系（一台车只能干一个任务）
         │
         ▼
层次 3：【多车独立算路 + 并发 VehicleOrchestrator】
         "每台车，你自己怎么走？"
         车 A 领到任务 → 算自己的起点→终点路径 → 拆指令 → 发 PLC
         车 B 领到任务 → 算自己的起点→终点路径 → 拆指令 → 发 PLC
         车 C 本来就有任务 → 继续执行自己的指令队列
         → 各算各的最新快照（不需要同 BuildId）
         → 算完去 ResourceLease.Acquire，失败的重算
```

**旧项目的问题**：层次 2 和层次 3 混在 `DealOneTaskStatus` 的一个 foreach 里做——既"选哪台车"又"算路径"还"拆指令"。选车时没有同 BuildId 保障（逐台 foreach，第 1 台和第 5 台看到的世界不一样），指令调度又全局串行。

#### 2.4.2 层次 2：批量派车为什么要同 BuildId

```csharp
// DispatchPolicy.DispatchBatchAsync
public async Task<DispatchResult> DispatchBatchAsync(
    List<TaskRequest> newTasks,
    List<Vehicle> idleVehicles)
{
    // 只 Get 一次，后续所有算路共用这同一张快照
    var snap = _mapSnapshotCache.Get(idleVehicles.First().CurrentLayer);
    // snap.BuildId = 105，这个值在整个 DispatchBatchAsync 里不变

    // 对每个 (任务, 车) 组合算代价
    var costMatrix = new double[newTasks.Count][idleVehicles.Count];
    for (int t = 0; t < newTasks.Count; t++)
        for (int v = 0; v < idleVehicles.Count; v++)
            costMatrix[t][v] = _planner.Plan(snap, idleVehicles[v].Pose, newTasks[t].EndPose).TotalCost
                + EmptyRunPenalty + BatteryBonus + ...;

    // 匈牙利算法：总代价最小的分配胜出
    var assignment = _hungarian.Solve(costMatrix);
    // 分配完，批量 Acquire 选中路的起点锁
}
```

**必须同 BuildId 的理由**：候选车之间是竞争关系。如果车 A 基于 BuildId=100 算到"距离很近（代价 5）"，车 B 基于 BuildId=101 算到"距离也近（代价 6）"，选车就不公平——BuildId=101 可能只是比 100 多重建了一次（hasGoods 变了一个 cell），候选车看到的世界不一致。

**旧项目对应**：`DealOneTaskStatus` foreach 逐台选，没有代价模型，优先级硬编码在 task_kind 排序里。选到第 5 台车的时候前 4 台已经占了锁、堵了路，第 5 台看到的世界和第 1 台完全不一样。

#### 2.4.3 层次 3：多车独立算路为什么不需要同 BuildId

```csharp
// 每台车一个 VehicleOrchestrator，并发运行
foreach (var vehicle in allVehicles)
    _ = Task.Run(async () => await _orchestrator.RunAsync(vehicle));

// 每台车内部
async Task RunAsync(Vehicle vehicle) {
    while (vehicle.HasNextInstruction) {
        var instr = vehicle.NextInstruction();
        // 各算各的最新快照，不共享 BuildId
        var snap = _mapSnapshotCache.Get(instr.Layer);
        var route = _planner.Plan(snap, vehicle.Pose, instr.EndPose);
        var acquired = await _lease.TryAcquire(route.Reservations);
        if (!acquired) {
            // 有冲突，释放已持有的，重算
            await _lease.ReleaseAll(route.Reservations);
            continue;   // 下一轮再算，这次会拿到更新的 BuildId
        }
        // 覆盖式下发：适配层负责拆段与发送，内核只等进度事件
        await _commandPort.DispatchRouteAsync(vehicle.RmsId, route, ct);
        await WaitForProgressEvent(vehicle.RmsId, route.RouteId, ct);
    }
}
```

**不需要同 BuildId 的理由**：每台车独立决策，不需要和别人公平比较。算完 Route 后**直接去 ResourceLease.Acquire**——那才是真正的锁入口。BuildId 不一致没关系，ResourceLease 会兜底：

```
T: 车 A 拿 BuildId=105 算路 → Route.Reservations 包含 cell_3_5 → Acquire 成功
T+1: 车 B 拿 BuildId=106 算路 → Route.Reservations 也包含 cell_3_5 → Acquire 失败
T+2: 车 B 释放已持有的锁 → 重算 → 新路径绕开 cell_3_5 → 再 Acquire 成功
```

**如果强行让层次 3 用同 BuildId 会怎么样？** 假设我们让所有 Orchestrator 都拿着 BuildId=105 算路，但 BuildId=106 已经重建过了（某台入库 hasGoods 变了）。车 B 拿着 BuildId=105 看不到任何变化，算出来的路和车 A 的锁冲突 → Acquire 失败 → 重算。**还不如让每台车都拿最新快照，至少算路时已经看到别人锁了哪些格，冲突概率更低**。

#### 2.4.4 三种场景的决策视角对比

| 维度             | 层次 2：批量派车                                  | 层次 3：多车独立算路（每车指令队列）                         |
| ---------------- | ------------------------------------------------- | ------------------------------------------------------------ |
| **业务语义**     | "10 个新入库任务，12 台空闲车，谁去干哪个？"      | "车 A 领到任务了，它怎么走？"                                |
| **参与者关系**   | **竞争**——一台车只能干一个任务                    | **独立**——各算各的，Acquire 锁时竞争                         |
| **BuildId 要求** | **必须同一**——保证决策视角一致                    | **各自最新即可**——Acquire 兜底                               |
| **算路次数**     | N 任务 × M 候选车（全部算完再分配）               | 1 车算 1 路（每次）                                          |
| **选车算法**     | 匈牙利 / 拍卖 / 贪心                              | 无——车已经被分配了                                           |
| **锁时机**       | 分配完批量 Acquire（或每台分配后立即 Acquire）    | 算完路立即 Acquire                                           |
| **失败重试**     | 整体重跑 Dispatch                                 | 单车重算                                                     |
| **旧项目对应**   | `DealOneTaskStatus` foreach（逐台选，无代价模型） | `RmsInstructionsScheduleCommandHandler` 一拍一条（全局串行） |

---

## 3. 路径规划 PathPlanner + 预约表

### 3.1 时间片（拍）的定义

**拍长 = SiteMap.TickMs**（全局统一，所有预约表/Route/租约的时间窗都用它索引）。推荐取"最小动作耗时的 1/2 ~ 1 倍"（四向车直行 1.8s → 拍长 1s，动作耗时向上取整到拍数）。

**另一条约束**：拍长量级应与"位置上报周期"同量级（四向车心跳 0.5s → 拍长取 0.5~1s）。因为在线校正的观测粒度就是位置上报频率，拍长比它小太多没有意义，大太多则校正过于粗糙。具体值从配置读，内核只要求"可配置且量级一致"。

拍用整数 `t` 表示，`t × TickMs` 就是真实秒数。这意味着：
- 四向车直行 1.8s → 取整 2 拍 → 路口格的时间窗从 `t=5` 到 `t=7`
- 慢车（倍率 1.5）换向 5s → `ceil(5×1.5)=8拍` → 换向格时间窗拉长到 8 拍
- 预约表的 `_cells` 字典用 `t` 当 key，不需要存真实秒数

### 3.2 预约表 ReservationTable（规划期索引，不是真账本）

ReservationTable **不是第二个真源**，它是 ResourceLease 的"时间维投影 + 本轮规划草稿"：

```csharp
public class ReservationTable {
    // ===== 只读部分：从 ResourceLease 投影，全局共享、立即可见 =====
    SortedDictionary<int, Dictionary<int, Reservation>> _committed;  // cellIdx → t → Reservation（别人已经 Commit 的）

    // ===== 可写部分：本轮规划的私有草稿 =====
    SortedDictionary<int, Dictionary<int, Reservation>> _localDraft; // cellIdx → t → Reservation（本轮 Plan 临时放的）
    SortedDictionary<Resource, Reservation> _globalCommitted;        // 提升机/充电位等（已 Commit）
    SortedDictionary<Resource, Reservation> _globalDraft;           // 提升机/充电位等（本轮草稿）

    // ===== 查询 =====
    bool IsFree(int cellIdx, int t) {
        // 别人 Commit 的 + 本轮自己草稿的，都算占用
        return !_committed.TryGetValue(cellIdx, out var committed) || !committed.ContainsKey(t)
            && !_localDraft.TryGetValue(cellIdx, out var local) || !local.ContainsKey(t);
    }
    bool IsFreeGlobal(Resource r) => !_globalCommitted.ContainsKey(r) && !_globalDraft.ContainsKey(r);

    // ===== 写入（只写草稿部分）=====
    void Reserve(int cellIdx, int fromT, int toT, Reservation r) {
        for (int t = fromT; t <= toT; t++) _localDraft.GetOrAdd(cellIdx).GetOrAdd(t, _ => r);
    }
    void ReserveGlobal(Resource r, int fromT, int toT, Reservation rsv) => _globalDraft[r] = rsv;

    // ===== 收尾 =====
    ReservationTableSnapshot ExtractDraft();   // 把本轮草稿抽出来，给 Commit 用
    void Abort();                               // 规划失败 → 直接丢草稿，一条不落下
}

public record Reservation(int RmsId, int Priority, string Reason);
```

**三种预约表方案的选择（取 B 的并行性 + A 的可见性）**：

| 方案                                                    | 做法                                                         | 取舍                                                         |
| ------------------------------------------------------- | ------------------------------------------------------------ | ------------------------------------------------------------ |
| A：全局共享一份                                         | 所有 Plan 读写同一张表                                       | 并发 Plan 串行化写 → 瓶颈                                    |
| B：每轮 Plan 拿快照副本                                 | Plan 开始拷一份只读的，本轮 Reserve 只写自己副本             | 无锁并行；但两台车同时规划时彼此看不见 → Commit 时才暴露冲突 |
| **本设计：共享只读投影 + 私有草稿 + Commit 时空锁合并** | 读侧从 ResourceLease 投影（全局可见，Plan 时就能看到别人的 Commit）；写侧每车私有草稿（并行无锁）；Commit 时统一写 ResourceLease | 大多数路口冲突在规划期消解；真撞上时 Commit 精确报冲突 → 局部修复重算 |

**关键规则**：
1. ReservationTable 不持久化，进程崩溃直接丢，不影响 ResourceLease（唯一真账本）。
2. 规划期只读"已 Commit 的别人的预约"，写"自己的草稿"——不会看到**同一时刻其他车还没 Commit 的规划**（并行 Plan 天然隔离）。
3. Commit 是唯一的写回口——Plan 成功 → 把 Route 的时间窗一次性写进 ResourceLease；Plan 失败 → Abort 丢弃草稿。

### 3.3 PathPlanner 接口（SIPP-lite 实现）

```csharp
public interface IPathPlanner {
    Route Plan(MapSnapshot map, ReservationTable rt,
               IVehicleAdapter vehicle, Pose start, Pose goal, int priority);
}
```

**输出 Route**：

```csharp
public record Route(
    List<Pose> Poses,                              // 路径点
    List<(int CellIdx, int fromT, int toT)> Reservations,  // 需要持有的时间窗（每格的占用区间）
    List<Resource> Needs,                           // 提升机/换层口等全局资源（也带时间窗）
    double TotalCost,                               // = Σ ActionCost = Σ 动作耗时秒数（Cost = Duration）
    bool Success,
    string FailReason);
```

**SIPP-lite 实现要点**：

- **状态空间**：`(cellIdx, t)`，起点 t = 当前拍数 + 预测运动时间（按 `vehicle.GetDuration` 推）。
- **邻居展开**：由 `IVehicleAdapter.Expand` 决定，不写死四向方向。
- **t 推进**：每个节点展开时，t 推进 = `vehicle.GetDuration(moveAction)` 换算成拍数。**不同车同动作耗时不同**（慢车换向 8 拍、快车 4 拍），Route.Reservations 的时间窗自动包含这个差异——预约表天然看到真实占用。
- **预约表 `IsFree` 是硬约束**，冲突绕行或原地等待；等待动作 = 原地不动 + t 推进 1 拍，代价由 `vehicle.GetDuration(MoveAction.Wait)` 决定。
- **时间窗缓冲区**：`IsFree` 检查时前后各加 1~2 拍安全余量（配置化，直行抖动小 buffer=1，换向机械抖动大 buffer=2）。
- **开放表**：`PriorityQueue<(FScore, Node)>`；节点内部有独立 `GScore/Parent`，**绝对不回写 `MapSnapshot.CellMeta`**。
- **关闭列表**：`HashSet<(cellIdx, t)>`，避免重复入队。

**为什么不用全局 CBS**：CBS 复杂度 O(N!·4^N)，先做"时间维 + 优先级冲突消解 + 关键通道轻量 CBS"，18 车足够；规模化再升级。

### 3.4 路口场景的端到端例子（预约表天然解决）

```
时间 T：路口格 42 此刻空闲，8 台车同时算路

车 A（健康车，倍率 1.0）：
  Route.Reservations 包含 (42, t=10, t=15)  ← 直行 2 拍 + 换向 5 拍 = 7 拍？
                                              实际：起点到路口 8 拍，路口直行占 2 拍
车 B（齿轮磨损车，倍率 1.5）：
  Route.Reservations 包含 (42, t=15, t=22)  ← 直行慢，到达路口晚 5 拍
  → Commit 成功（t=15 > 车 A 的 t=15）

车 C（新齿轮快车，倍率 0.9）：
  Route.Reservations 包含 (42, t=13, t=18)  ← 到达路口早 2 拍
  → Commit 冲突：车 A 占了 t=15~17 → 冲突报告精确到 {cell=42, t=15, owner=A}
  → 局部修复：重算冲突点前后几格，把自己时间窗整体后移 4 拍 → (42, t=19, t=24) → 再 Commit 成功
```

**预约表的核心收益**：冲突在规划期暴露（C 的 Plan 阶段能看到 A/B 已经 Commit 的），大多数路口抢行在 Route 里就错开了，根本走不到 Commit 冲突。真撞上了，`Conflict` 报告精确到哪一格哪一拍——修复只需重算冲突点附近，不是整条路径从头来。

---

## 4. 资源租约 ResourceLease（唯一真账本，持久化）

### 4.1 资源类型

```csharp
public enum ResourceType { Cell, Elevator, ChangeLayerPort, ChargingStation, ZoneLock }
public record Resource(ResourceType Type, int SiteId, int Layer, int X, int Y);
```

四向车的 `CellLeaseService`（`CellLeaseService.cs`）只覆盖 `Cell`，现在扩展成统一入口。

### 4.2 时空锁（核心升级：格子 + 时间窗的二维约束）

**旧锁的问题**："格子是否被占"是一维判定——车 A 锁了路口格 TTL 30 秒，哪怕它只经过 2 秒，B 重算时看到"被占"只能绕路或干等。预约表的时间维收益被 Commit 那一刻吃掉。

**新锁**：同一个 `Resource(Cell, ...)` 可以存在多条**不重叠时间窗**的租约。"冲突"定义是"我的时间窗和已有租约的时间窗是否有重叠"，不是"格子是否被占"。

```csharp
public record Lease(
    Guid LeaseId,
    Resource Resource,
    int OwnerRmsId,
    int Priority,
    int FromTick,                     // ===== 时间窗起点（拍）
    int ToTick,                       // ===== 时间窗终点（拍，含）
    DateTime AcquiredAtUtc,
    DateTime? SuspectSinceUtc,        // 进入 Suspect 的时间（TTL 超时后标记，不释放）
    LeaseStatus Status,               // Active / Suspect / Quarantine / Released
    string Reason,                    // 对应哪条 Route / 哪步任务
    Guid? ParentLeaseId);             // 整条 Route 的根租约（用于批量释放）
```

**同一格子的多条租约**（路口场景）：

```
Lease#1: Cell(01,10,5), Owner=车A, FromTick=10, ToTick=17, Status=Active
Lease#2: Cell(01,10,5), Owner=车B, FromTick=18, ToTick=25, Status=Active   ← 时间窗不重叠，两个都成功
```

**时间窗缓冲区**：Commit 时对每条 Reservation 的 `fromT/toT` 前后各加 1~2 拍安全余量（配置化，直行 buffer=1、换向 buffer=2）——现场位置事件延迟或车慢几拍不会导致冲突漏判。

### 4.3 租约状态机（不自动释放）

**TTL 的语义是"失联告警信号"，不是"自动释放触发器"**。租约的生命周期 = 物理占用周期，唯一释放条件是"确认车已物理离开"：

```
Active ──失联超 TTL 未 Renew──▶ Suspect ──人工确认车已移走──▶ Released
  │                              │
  │                              ├──车重新上线 + 位置对账一致──▶ Active（恢复 Renew）
  │                              │
  │                              └──现场确认车还在物理位置────▶ Quarantine（故障隔离，保留租约但标记格子为长期障碍）
  │
  └──车离开（位置事件确认）──▶ Released
```

**各状态语义**：

| 状态           | 含义                                                 | 其他车如何看待                                          |
| -------------- | ---------------------------------------------------- | ------------------------------------------------------- |
| **Active**     | 正常，持有者在 Renew                                 | 占用中，时间窗严格遵守                                  |
| **Suspect**    | 失联超 TTL（可能进程崩/断网），但车可能物理还在      | **继续视为占用**，进人工处置队列                        |
| **Quarantine** | 现场确认车物理还占着（机械故障卡住、下电停在格子上） | **长期占用**，Plan 时直接视为不可通行，绕不开的任务挂起 |
| **Released**   | 已释放，时间窗过期且车确已离开                       | 空                                                      |

**为什么 TTL 到期不自动释放**：进程崩了/网络断了/车下电了，**车不会瞬移走**。自动释放等于向系统撒谎"格子空了"，下一台车 Plan 时就会把路铺进去 → 撞车。

### 4.4 租约操作（按全局有序 key + 时空判定）

```csharp
public interface IResourceLease {
    // ===== Commit：一次性写入 Route 整条时间窗 =====
    TryAcquireResult TryAcquireRoute(Route route, int rmsId, TimeSpan ttl);

    // ===== 单租约操作 =====
    TryAcquireResult TryAcquire(IReadOnlyList<LeaseTemplate> templates, int rmsId, TimeSpan ttl);
    Task RenewAsync(Guid leaseId, TimeSpan ttl);         // 周期续期
    Task ReleaseAsync(Guid leaseId);                      // 确认车已离开时调（唯一正常释放入口）
    Task ReleaseByParentAsync(Guid parentLeaseId);        // 整条 Route 的根租约 → 批量释放
    Task SuspectAsync(Guid leaseId);                      // TTL 超时 → 标记 Suspect
    Task QuarantineAsync(Guid leaseId);                   // 人工确认还在 → 标记 Quarantine

    // ===== 查询 =====
    IReadOnlyList<Lease> ListActive(Resource r);          // 某格所有活跃租约（用于预约表投影）
    IReadOnlyList<Lease> ListOverlapping(Resource r, int fromT, int toT);  // 某格某时间段的冲突租约
    IReadOnlyList<Lease> ListSuspect();                   // 人工处置列表
}
```

**TryAcquire 的冲突判定**（时间窗重叠，不是"格子是否被占"）：

```csharp
TryAcquireResult TryAcquire(IReadOnlyList<LeaseTemplate> templates, ...) {
    // 1. 全局有序 key 排序（ResourceType → SiteId → Layer → X → Y → FromTick）——防 ABBA
    var sorted = templates.OrderBy(t => t.Resource).ThenBy(t => t.FromTick).ToList();

    // 2. 逐个检查：是否与已有 Active/Suspect/Quarantine 租约时间窗重叠
    foreach (var t in sorted) {
        var existing = ListActive(t.Resource);
        var overlap = existing.FirstOrDefault(e => t.FromTick <= e.ToTick && t.ToTick >= e.FromTick);
        if (overlap != null) return TryAcquireResult.Conflict(t.Resource, overlap.OwnerRmsId, overlap.ToTick);
    }

    // 3. 全部通过 → 持久化写（Redis/DB），批量提交，任何一个写失败 → 全部回滚
    // 4. 返回成功，每条 Lease 带 LeaseId
}
```

**Release 时的校验**（防止误释放）：

```csharp
Task ReleaseAsync(Guid leaseId) {
    // 额外校验：这个 Lease 对应的 Resource 当前是否还有车物理占着
    var lease = await _store.GetAsync(leaseId);
    var vehiclesAtResource = await _vehicleStateProvider.ListAtResourceAsync(lease.Resource);
    if (vehiclesAtResource.Any()) {
        // 车还在！不释放，抛"僵尸占用"告警
        await Log.WarnAsync("租约对应的 Resource 还有车物理占用，拒绝释放", ...);
        return;
    }
    await _store.ReleaseAsync(leaseId);
}
```

### 4.5 运动中的车——滑动窗口租约

正常执行中的车，租约从"整条 Route 的时间窗"降为**贴身占用**：每前进一格，释放上一格、加锁下一格。这防止"车头进了右格、车尾还压在左格"时别的车贴上来。

```csharp
// VehicleOrchestrator 每拍执行
async Task OnTickAsync(Vehicle v) {
    var currentLease = _store.GetLease(v.CurrentCellIdx);     // 持有中
    var nextLease = _store.TryAcquire({ current + 1 });       // 锁下一格（滑动窗口扩展）
    if (!nextLease.Success) {
        // 下一格被抢了 → 原地等，等对方释放或重算
        return;
    }
    // 前进一格，释放旧租约
    await _lease.ReleaseAsync(currentLease.LeaseId);
}
```

Route 的整条时间窗租约**先释放**（Commit 后转交给 Orchestrator 管理滑动窗口），防止长时间占用——**租约随真实位置走，不跟随规划时间窗**。

**位置模型的物理前提（四向车的真实语义）**：

四向车只在上报时"扫到条码/位置标识"，处在两个货位中间时上报的是**上一个条码坐标**。所以 `VehicleStateStore` 里的字段不是"实时位置"，而是 **`LastConfirmedCell`（最后确认格）**，滞后量 = 0~1 个格段 + 一个上报周期。

这决定了滑动窗口不是"可选增强"，而是**必需品**：

```
车报 A（最后确认格），物理上可能已经压在 B
  → A、B 同时视为占用（Footprint 滑动窗口）
  → 再叠加"推断占用"：A→B 若是该车当前 Route 的行进方向，
    且已超过 A 的预计耗时（GetDuration × TimingMultiplier），则 B 即使无位置事件也推断为占用
```

**下发粒度 ≠ 锁定粒度（关键澄清）**：

- **硬锁范围**永远只有 `Footprint(当前位置)` ≈ 1~2 格，与 Route 多长、与适配层拆成几段**完全无关**
- **软预约范围**是整条 Route 的逐格时间窗，作用不是"挡住别人"，而是"让别人算路时知道我什么时候在哪"
  - 同向车可以踩尾流跟随（A 在 t=2 离开格 2，B 在 t=2 进格 1）
  - 横穿车可以错峰（A 在 t=40 才到格 25，B 在 t=20 穿过格 25）
  - 只有**对向车**必须等——这是单巷道的物理容量限制，拆段也解决不了

**所以"一条路线不拆会锁死几十个货位"在旧项目成立（空间锁），在新设计不成立（时空锁 + 滑动窗口）。** 拆不拆段、拆多长，见 §9.4。

### 4.6 四层安全防线（规划 → 执行 → 物理）

```
防线 1：规划层——时间窗预约（ReservationTable.IsFree = 硬约束）
        B 的 Plan 阶段看到 A 的时间窗，自动错开
        ↓ 失效条件：A 实际走的比预测慢（比如卡住）

防线 2：在线校正——位置事件驱动时间窗平移
        A 卡在路口 → 最后确认格停在路口 → Orchestrator 把 A 的后续时间窗整体后移
        B 的 Route 还没执行 → 被通知"从 t=12 改为 t=18"
（注意：位置本身就滞后一个格段，校正必须按"最后确认格 + 推断区间"平移，不能按精确位置）
        ↓ 失效条件：校正还没传播到 B，B 已经到路口前一站了

防线 3：执行层——进格前占用复核（最后否决权，不可跳过）
        B 每次放行进入目标格前，查三件事：
          ① 目标格的 LastConfirmedCell 不等于任何车
          ② 目标格不在任何车的"推断占用区间"内（车报 A + 正在走向 B → B 也视为占用）
          ③ 目标格没有处于 Quarantine 的租约
        发现 A 还在路口 → **不放行，原地等**，周期性重查
        哪怕时间窗到了、租约在手，这条也必须过
        ↓ 失效条件：位置传感器故障报假位置（此时只剩防线 4）

防线 4：硬件安全回路——防撞开关 / 安全 PLC / 急停
        bypass 整个 RCS 直接切断动力，RCS 只负责接急停信号（收到后冻结所有下发、隔离故障车）
        ↓ RCS 管不到，也不应该管
```

**核心铁律**：**租约（时空锁）是规划工具，永远不能作为执行层放行的唯一依据。租约有效 ≠ 可以开进去；租约过期 ≠ 格子是空的。放行条件 = 租约有效 + 时间窗到了 + 目标格无占用（最后确认格 + 推断区间）。**

**RCS 的安全边界**：如果位置传感器本身故障并错误上报，防线 1~3 全部被穿透——这时唯一剩下的防线是硬件安全回路。**安全回路必须独立于调度软件**，RCS 不替代防撞开关，只负责"接急停 → 冻结下发 → 隔离故障车 → 保留其租约"。这条要在方案评审时就顶回去，不能接受"所有安全都由 RCS 软件兜底"的要求。

### 4.7 进程崩溃后的重启对账

```
调度进程崩溃
  ↓ 租约持久化在 Redis/DB，一条不丢
进程重启
  ↓
① 加载所有持久化租约（Active + Suspect + Quarantine）
② 等适配层的上行事件恢复：第一批 PositionChanged 到达
   （内核不直接读 PLC/设备，那是适配层的事，见 §1.1）
③ 对账：
   租约格 == 车的 LastConfirmedCell  → 恢复 Active，恢复 Renew，一切照常
   租约格 != 任何车位置              → 转 Suspect，告警（多等几个上报周期再判，位置刷新有滞后）
   车无响应（Offline）               → 租约保留，车标记 Offline，按"最后已知位置 + 推断区间 + 全部持有租约"视为占用
④ 恢复调度：失联车的 Route 剩余部分挂起，不派别的车走那段
```

**宁可多占，不能少占**——漏放一个格子就可能有车开进去。

### 4.8 与 Route 的关系

`PathPlanner.Plan` 返回的 `Route.Reservations` 已经按时间窗列好了每个 cell 的占用区间；在 Route 被 Orchestrator 采纳时，Orchestrator 调 `ResourceLease.TryAcquireRoute(route, rmsId, ttl)` 一次性拿整条 Route 的所有时间窗租约，成功才开始发送指令。这一步失败 → 路径作废、重新规划。

**这解决了"算出路被别人占"的根因**——算路时看的是带预约表的地图，发指令前再确认一次租约，不会出现"有人捷足先登"。

### 4.9 人工处置配套

"永不自动释放"意味着人工是最后的释放者，必须配套：

- 监控大屏/告警列表里有"可疑租约（Suspect）"专区：哪个格、哪台车、失联多久、最后已知位置
- 人工处置操作：确认移走 → Release；确认还在 → Quarantine（长期障碍）；一键隔离故障车的全部租约（整条 Route）
- **没有这个 UI，"幽灵租约"会永远堵路**——可用性问题转化成了运维流程问题，流程必须真存在。

---

## 5. 死锁模块

### 5.1 WaitForGraph（由 ResourceLease 维护，不由 remark 文本切）

```csharp
public record WaitForEdge(int FromRmsId, int ToRmsId, Resource BlockedBy, string Reason);

public class WaitForGraph {
    // 每当 RmsId 等 Resource，且 Resource 当前 owner != self → 加边
    // 每当 Resource 释放、Owner 变为空、Owner 取消等待 → 删边
    List<WaitForEdge> Edges { get; }
    bool HasCycle(out List<int> cycleRmsIds);  // 标准 DFS
}
```

**单一真源**：WaitForGraph 的输入**只能**来自 ResourceLease，任何地方不能再切 remark 文本。

### 5.2 预防 > 解除

- **预防**：申请锁必须全局有序（§4.2）；禁止"拿到 A 再去等 B 再回头占 C"的交错申请。
- **环路实时检测**：每次 `WaitForGraph.AddEdge` 后跑一次 DFS 环检测，O(V+E)，V 是车数（≤100）、E 通常 ≤ 车数 × 锁数。
- **解除策略（四级）**：
  1. **退让**：让某台车重新规划路径（重算 Route → 释放旧预约 → 新 Route 避开）。
  2. **重算**：把冲突的几台车一起重算，走 SIPP 重新对齐时间窗。
  3. **取消**：取消其中一台的低优先级任务，释放它持有的锁。
  4. **人工**：前三种都失败 → 上报，保持现场可观测（不自动删指令/任务，让调度器停在安全状态）。

### 5.3 Victim 选择

```csharp
int ScoreVictim(int rmsId) =>
    - taskPriority         // 优先级低的先当 victim
    + remainingPathSteps   // 剩余路径短的重算成本低
    + (hasGoods ? 100 : 0) // 载货的别轻易牺牲
    + battery              // 电量低的别让它乱跑
    - conflictCount;       // 冲突多的优先处理
```

**旧代码 5 次避让后不再避让** → 改成"victim 选择里把"已避让次数"加罚，让它尽量不成为 victim，但不设硬上限；真到最后就是取消它的任务"。

### 5.4 停滞检测（按 TimingMultiplier 动态算阈值）

**旧项目问题**："Executing 状态 2 分钟没动 → Failed"——固定阈值，慢车（TimingMultiplier=1.5）正常直行要 3 拍（3 秒），如果路口前等了 2 拍，实际走了 1 拍还没出格就可能被误判为"卡住"。

**新设计**：停滞检测阈值由动作耗时 + TimingMultiplier + 安全缓冲区推导，**没有硬编码秒数**：

```csharp
// 全局配置（进 SiteMap 或独立配置项）
record StagnationConfig(
    double BufferRatio,       // 动作耗时的 buffer 比例（默认 0.3，即 30% 余量）
    int ExtraTicks,           // 额外安全拍数（默认 2）
    double LoadedBufferBonus  // 满载额外 buffer 比例（负载可能稍慢，默认 0.2）
);

// 停滞检测阈值（拍数）= ceil(动作基础拍数 × TimingMultiplier × (1 + BufferRatio + LoadedBufferBonus)) + ExtraTicks

// 例：
// 健康车（倍率 1.0）直行（基础 2 拍）：ceil(2×1×(1+0.3))+2 = ceil(2.6)+2 = 5 拍
// 慢车（倍率 1.5）换向（基础 5 拍）：ceil(5×1.5×(1+0.3))+2 = ceil(9.75)+2 = 12 拍
// 快车（倍率 0.9）换向（基础 5 拍）：ceil(5×0.9×(1+0.3))+2 = ceil(5.85)+2 = 8 拍
```

**两类异常必须分开判**（阈值、告警级别、处置流程都不同）：

| 现象                                                         | 语义                                        | 归属                                           | 处理                                                         |
| ------------------------------------------------------------ | ------------------------------------------- | ---------------------------------------------- | ------------------------------------------------------------ |
| **位置停滞**：位置事件还在来，但 `LastConfirmedCell` 不动超过阈值 | 车卡住 / 机械故障 / 读不到标识              | 内核（按上表算阈值）                           | 下方 ①~⑤ 处理链                                              |
| **Offline**：适配层判定失联并发布 `Offline` 事件             | 车掉线 / 通讯故障，连"车自己在干嘛"都不知道 | 适配层判原始（几秒没上报算掉线），内核消费事件 | 租约转 **Suspect（不释放）**，车标 Offline，按"最后已知位置 + 推断区间"视为占用 |

**掉线比卡住更严重**——卡住至少还知道车在哪；掉线时连位置都是最后一次的。所以掉线必须立刻告警并隔离路段，不能等停滞阈值。

**停滞检测触发后的处理链**：

```
停留 > 预测阈值
  ↓
① 告警：通知人工"X 号车在 (格 Y) 异常停滞 N 拍"
② 故障隔离：车标记 Fault，租约保留（不释放！车还物理占着），但标记 "故障持有"
③ 影响扩散：该格标记为"临时障碍"，其他车后续 Plan 时绕行；绕不开的任务挂起
④ 依赖它的后续车辆：原地等待超时 → 重规划（换路/换任务顺序）
⑤ 人工处置：修好了/拖走了 → 解除 Fault → Release(leaseId) 前必须校验目标格无占用（最后确认格 + 推断区间）→ 恢复调度
```

**注意租约保留**：车卡在那里物理占着格子，租约释放了反而危险（下一台车 Plan 时以为格子空了）。Release 前必须经过 §4.4 的位置校验。

---

## 6. 状态机集中化

### 6.1 小指令状态（替代 status=0/1/2/3/5/6/66/994）

```csharp
public enum InstructionStatus {
    New,           // 刚生成，没发
    Sent,          // 已下发，等车回执
    Acked,         // 车已回执（之前的 status=2）
    Executing,     // 执行中（status=3）
    Completed,     // 完成（status=999）
    Failed,        // 执行失败（status=5）
    Resending,     // 重发中（旧 status=6，现在显式）
    Cancelled      // 被取消
}
```

### 6.2 任务状态 + 任务类型

```csharp
public enum TaskStatus { New, Selected, Running, Completed, Failed, Cancelled }
public enum TaskKind { None = 0, Evasion = 100, Charge = 99, ChargeStart = 97, ChargeEnd = 98, ChangeLayer, Inbound, Outbound, Move, Relocate }
```

### 6.3 显式迁移表 + 超时

```csharp
public class InstructionStateMachine {
    public (InstructionStatus NextStatus, TimeSpan RetryIn, int Backoff) Transition(InstructionStatus current, InstructionEvent ev);
    // 每个状态有明确的迁移；暗状态不允许出现
}
```

| 当前状态  | 事件     | 下一状态  | 超时               | 失败策略                                          |
| --------- | -------- | --------- | ------------------ | ------------------------------------------------- |
| New       | Send     | Sent      | 0                  | —                                                 |
| Sent      | Ack      | Acked     | 120s               | → Resending（指数退避，最多 5 次）→ 5 次后 Failed |
| Acked     | 前进中   | Executing | （等到达）         | —                                                 |
| Executing | 完成     | Completed | 2min 没动 → Failed | 失败后重算 Route                                  |
| Resending | Ack      | Acked     | —                  | —                                                 |
| Resending | 重试耗尽 | Failed    | —                  | 释放 Route 锁 + 重派任务                          |
| *         | 取消     | Cancelled | 0                  | 释放 Route 锁                                     |

**status=994（死锁降级）** → 不再用整数，改成 `TaskKind.Evasion` 或在任务上挂 `Reason = DeathLock`，死锁解除时由 Orchestrator 统一清理。

### 6.4 事件驱动，轮询降级

旧代码 3s 一拍把全表拉回来轮询 → 改成：

- 位置事件到达 → 更新 `VehicleStateStore` → 触发 `Orchestrator.OnProgress(routeId, status, lastConfirmedCell)`。
- 只有定时超时检查才是轮询（Hangfire 保留，但扫描范围缩小到"Sent/Acked 超时中的指令"）。

---

## 7. 避让模块（重构为候选生成器 + 评分器）

### 7.1 候选生成器

```csharp
public interface IEvasionCandidateGenerator {
    Task<List<Pose>> GenerateAsync(MapSnapshot map, VehicleState self, VehicleState blocker, SiteMap site, CancellationToken ct);
}
```

- `FourWayEvasionGenerator`（四向车实现）：母轨原点搜索半径 = `SiteMap.EvasionConfig.MotherTrackSearchRadius`（**不再写死 8/11/20**）；候选不足降级链 = 跳轨 → 换层 → 请求任务重排 → 告警。
- `AgvEvasionGenerator`（AGV 实现）：沿 lane 找空余 / 后退 / 进入专用避让区。
- **输入**：`SiteMap` + `MapSnapshot` + `IVehicleStateProvider`，**不查库**。

### 7.2 评分器（参数化 + 回放标定）

```csharp
public record EvasionScoringWeights(
    double PathSteps, double Congestion, double ZoneHeat,
    double RetreatDist, double ConflictDist, double RelativeHeat,
    double PreferredMaxStepsPenalty, double HeadOnPenalty, double LockOverlapPenalty,
    double CellTypeBonus);  // 所有系数从配置读，旧 PLogicAlgorithm.cs 里的经验值作为默认

public interface IEvasionScorer {
    double Score(Route route, EvasionScoringWeights w, BrPointRequestContext ctx);
}
```

**旧相向判定 bug** → 方向判定统一用 `Direction` 枚举 + `IsOpposite()`，不再手动切 `rsx == route[i+1].Y`。

### 7.3 回放基准（固定用例 + 量化指标 + 通过率门槛）

回放基准是"可验证先于可上线"（§0.2 原则 6）的具体落地——任何算法改动先跑基准，**未通过则拒绝合并**。基准数据从旧现场（30×20/8 车）固化，覆盖所有讨论过的痛点场景。

#### 7.3.1 基准用例清单（首批 10 条）

| 编号     | 场景                   | 输入                                                   | 期望输出                                                     | 关联讨论                   |
| -------- | ---------------------- | ------------------------------------------------------ | ------------------------------------------------------------ | -------------------------- |
| **B-1**  | 正常算路               | 起点 (01,3,5) 终点 (01,20,5)，其他车正常行驶           | Route.Reservations 时间窗连续无重叠，Cost = Σ Duration       | §3 SIPP-lite 基本路径      |
| **B-2**  | 路口抢行               | 4 台车从不同方向同时规划经过同一路口                   | Commit 冲突率 ≤ 5%；重算率 ≤ 15%；无死锁；路口平均等待 ≤ 5 拍 | 路口时空锁讨论             |
| **B-3**  | 慢车混行               | 同型号 8 台，其中 2 台 TimingMultiplier=1.5，2 台 =0.9 | 调度器自然负载均衡：快车派远活、慢车派近活；整体吞吐 ≥ 100%（相对全健康车） | 慢车倍率 + 代价模型        |
| **B-4**  | 换向耗时建模           | 一条路径有 0 次换向 vs 同距离 4 次换向                 | 后者耗时 ≥ 前者 2×（四向车换向 5 拍 vs 直行 2 拍）；搜索选择正确路径 | 动作耗时模型               |
| **B-5**  | 资源有序申请           | 两车同时申请格子 {A, B} 和 {B, A}                      | ABBA 锁死不发生；WaitForGraph 无环；至少一台成功             | WaitForGraph + 有序 key    |
| **B-6**  | 死锁恢复               | 4 车交叉路口环状等待                                   | Victim 选择正确（优先级最低、剩余路径最短、电量充足那台）；解除后其他车继续执行 | Victim 选择 + 四级策略     |
| **B-7**  | 进程崩溃重启           | 运行中杀掉进程，10 秒后重启                            | 租约不丢；重启对账通过；剩余任务正常推进；无撞车             | 重启对账流程               |
| **B-8**  | 停滞检测               | 一车在格子内停留超预测阈值                             | 触发告警；该格标记 Quarantine；其他车绕行；不触发误报        | §5.4 停滞检测              |
| **B-9**  | 长直线段 + 对向 + 跟随 | 一条 30 格单巷通道；同向跟随车 1 台、对向车 1 台       | 同向车踩尾流通过不等待；仅对向车等待（证明"下发段长 ≠ 锁定粒度"）；跟随车通过时无时间窗重叠 | §4.5 解耦、§9.4 切段       |
| **B-10** | 掉线隔离               | 运行中一台车停发位置事件（模拟 Offline）               | 租约转 Suspect 不释放；该车路段后续任务挂起；其他车不驶入其最后已知位置与推断区间 | §4.3 状态机、§5.4 两类异常 |

#### 7.3.2 基准数据格式

每个用例固定输入：

```yaml
# B-2 路口抢行用例
CaseId: B-2
Description: "4 台车从不同方向同时规划经过同一路口"
Site: 30x20/层1
TickMs: 1000                # 拍长 1 秒
VehicleModel: SXC-4W-V2     # 直行 2拍、换向 5拍
Vehicles:
  - { RmsId: 1, Pose: {x:5, y:10}, TimingMultiplier: 1.0 }
  - { RmsId: 2, Pose: {x:15, y:10}, TimingMultiplier: 1.0 }
  - { RmsId: 3, Pose: {x:10, y:5},  TimingMultiplier: 1.0 }
  - { RmsId: 4, Pose: {x:10, y:15}, TimingMultiplier: 1.0 }
Tasks:
  - { Vehicle: 1, Goal: {x:20, y:10} }
  - { Vehicle: 2, Goal: {x:0, y:10} }
  - { Vehicle: 3, Goal: {x:10, y:20} }
  - { Vehicle: 4, Goal: {x:10, y:0} }
IntersectionCellIdx: 200     # (10,10) 这个格子
Metrics:
  - CommitConflictRate ≤ 0.05    # 冲突率 ≤ 5%
  - RecalcRate ≤ 0.15            # 重算率 ≤ 15%
  - Deadlocks == 0               # 死锁必须为 0
  - AverageWaitAtIntersection ≤ 5  # 路口平均等待拍数 ≤ 5
```

#### 7.3.3 量化指标（每条用例都要过）

| 指标                  | 说明                                                 | 通过门槛（建议值，后续现场调）         |
| --------------------- | ---------------------------------------------------- | -------------------------------------- |
| **通过率**            | 每次改动跑全部用例，通过数量 / 总数                  | ≥ 100%（任何一条失败都不能合并）       |
| **Commit 冲突率**     | 成功 Commit 次数 / 总 Commit 尝试次数                | ≤ 5%（B-2 路口场景）                   |
| **重算率**            | 触发重算次数 / 总算路次数                            | ≤ 15%（B-2 路口场景）                  |
| **死锁率**            | WaitForGraph 检测到环路的次数                        | 0（所有用例）                          |
| **吞吐（指令/分钟）** | 整体完成指令数 / 运行时间                            | ≥ 20（比旧项目瓶颈 20 持平，后续优化） |
| **平均等待拍数**      | 每台车每次出发前的平均等待拍数                       | ≤ 5（B-2 路口场景）                    |
| **时间窗重叠率**      | ResourceLease 里已 Commit 的租约实际与别人重叠的比例 | 0（所有用例）                          |

**验证方法**：所有指标由仿真器输出，对比基准用例里的期望值。任何指标跌破门槛 → 改动拒绝合并。

#### 7.3.4 基准用例如何产出

1. 从旧现场录包（设备上报序列 + WMS 任务链 + 车轨迹 CSV）
2. 用仿真器重放，确认旧项目跑出的行为（哪些点会堵、哪些路口容易抢）
3. 固化输入（车初始 Pose、TimingMultiplier、MapSnapshot.BuildId）
4. 跑新内核，对比期望输出（Route、ReservationTable、ResourceLease 租约）
5. 标注指标阈值（用旧现场数据推），后续每次改动都跑同一组

**旧项目跑不出来的场景（如进程崩溃重启、慢车混行）** → 手动构造输入，指标阈值凭物理推导定（比如 B-3 慢车混行的吞吐不低于 100% 是物理极限，慢车不可能让整体变慢——但代价模型如果有 bug 会导致把慢车也派远活）。

---

## 8. 策略模块（派车、充电、换层）

### 8.1 DispatchPolicy（派车）

> 本节是 §2.4 层次 2「批量派车」的具体实现。**同 BuildId 保障**（所有候选车共用 `snap = cache.Get(layer)` 一次拿到的快照引用）是公平选车的前提，详见 §2.4.2。

- 输入：待分配任务集 `T` + 可用车辆集 `V`（从 `VehicleStateStore` 读）+ 同层 `MapSnapshot`（从 `MapSnapshotCache.Get(layer)` 拿一次，后续所有算路共用）。
- 输出：`task → vehicle` 匹配。
- 代价矩阵 `C[i][j] = Route.TotalCost·w1 + 起始区域拥堵·w2 + 电量不足罚分·w3 + 同层 bonus + 紧急度 bonus`。

  > **慢车/快车的自然负载均衡**（来自 §2.3 `ActionCost = Duration` + §2.1 `TimingMultiplier`）：Route.TotalCost = Σ `vehicle.ActionCost(moveAction)` = Σ 耗时秒数。同型号慢车（倍率 1.5）的 Route 耗时是健康车的 1.5 倍 → 代价矩阵里慢车的成本自动更高 → 匈牙利算法自然少派给慢车、或者派距离近的任务。**不需要写"慢车只派近活"的硬编码规则**，代价模型自己会算出来。

- 分配：匈牙利或拍卖，按任务紧急度批量，支持重派（某台车被抢占时整组重算）。
- 分配后批量 Acquire 所有选中车辆的起点锁 → 成功则下发任务，失败则整组重跑。
- **四向车/AGV 统一**：代价矩阵不关心车型，只关心 Route 和 Resource。

### 8.2 ChargingPolicy（充电）

- 触发条件：`battery ≤ threshold` + `预计续航 < 到最近充电位的距离·consumptionRate`。
- **能耗预测升级**：从"按格数估算电量"升级为"按动作累计"（和 §2.3 动作耗时复用同一套 VehicleModel 配置——换向/取放货是耗电大户），预测更准。
- 选充电位：SiteMap.ChargingStations 按当前层优先、空闲优先、排队最少优先；充电位是 Resource，通过 ResourceLease 预约（也带时间窗）。
- 选车：空闲优先、低电量优先、非紧急任务优先。
- 任务类型 97/98/99 → `TaskKind.ChargeStart/ChargeEnd/Charge`，**删除散落的 switch 硬编码**。
- **充电配置键读错 bug** → 配置先加载到 `SiteMap.ChargingPolicy`，所有读配置走这里。

### 8.3 ChangeLayerPolicy（换层）

- 提升机是 Resource；换层口是 Resource。
- "同一时刻只有一台车换层" → 由 `ResourceLease.TryAcquire(elevator)` 自然保证，不再靠 `interfaceService.SyncOutput("WMS", "LoadChangeLayer", …)` 查外部表。
- 选车：电量 ≥ `SiteMap.ChangeLayerPolicy.MinBattery`、当前层任务饱和、目的地层空闲、无故障、无紧急任务。
- 失败（提升机超时）→ 触发 §5.4 停滞检测；租约转 Suspect（不自动释放）；人工处置后恢复或 Quarantine；Victim 选择重试。

  > **注意**：旧设计"ResourceLease 超时自动释放提升机"已废弃（§4.3 核心原则 7：物理占用 > 软件状态）。提升机超时 ≠ 提升机空了——车可能卡在提升机里物理占着。正确做法：标记 Suspect → 告警人工 → 确认移走后 Release。

### 8.4 DeadlockPolicy（死锁）

- 输入：`WaitForGraph` 检测到环路。
- 动作：按 §5.3 的 Victim 选一台 → 退让/重算/取消/人工 四级。
- **不生成 task100**：旧代码把"死锁解除"做成一条避让任务插库 → 现在直接让 Planner 重算，ResourceLease 统一处理锁释放。

---

## 9. Orchestrator（协调层）

### 9.1 每车一条队列

> 本节是 §2.4 层次 3「多车独立算路 + 并发」的具体实现。各算各的最新快照、Acquire 兜底，详见 §2.4.3。

```csharp
public class VehicleOrchestrator {
    int RmsId { get; }
    Queue<Instruction> _q;   // 同车串行
    Task RunLoopAsync();     // 循环：取队头 → Plan → Lease → Send → Ack → 下一条
}
```

- 跨车并行：每台车一个 `VehicleOrchestrator`，共享同一个 `PathPlanner`、`ResourceLease`、`ReservationTable`（注意 ReservationTable 要加"按 Priority 插入"，避免低优先级先占住）。
- 每轮算路都 `MapSnapshotCache.Get(instr.Layer)` 拿最新快照，不缓存旧 BuildId——冲突靠 `ResourceLease.TryAcquire` 兜底，失败则释放重算。
- 批量 Claim：`DispatchPolicy` 每次认领一批车-任务对，分别交给对应的 `VehicleOrchestrator`。

### 9.2 幂等发送 + 失败回滚

```
Plan → Lease.TryAcquire(整条 Route) → 成功 → Send → Ack → Completed
                                  ↓ 失败
                          Release 已持有的 → 重新 Plan（可能换候选 / 换避让点）
Send 超时 → Resending（见 §6）
Resending 耗尽 → Failed → 释放 → 重派任务
```

**关键**：任何时候"Send 失败"都**不**把 Route 留在地图上——释放所有租约 + 释放预约表，然后重算。旧代码重发不重算、锁格不清理 → 现场永久堵死的根因。

### 9.3 Timer 统一收敛

旧 3s / 5s / 1min 多个 Hangfire → 保留，但缩小扫描范围：

- 指令调度：只扫 `Sent/Acked/Resending` 且超时的（不再全表拉回）。
- 死锁检测：每秒跑一次 WaitForGraph 环检测（O(V+E)，V ≤ 车数），不是每 5s 轮询 remark。
- 充电/换层：1min 节拍，输入从 `SiteMap` + `VehicleStateStore` + `ResourceLease` 拉，不查外部表。

### 9.4 指令下发：切段策略（适配层执行，内核只给 Route）

**内核侧**：`DispatchRouteAsync(rmsId, 完整Route)` 一次性交接，含逐格时间窗。内核**不参与**拆段。重算/避让时再次 Dispatch 新 Route 覆盖旧 Route（§1.2）。

**适配层侧**：四向车只支持直线行走，Route 有转弯必须拆成多段依次下发。切段规则（全部可配置）：

| 规则                     | 内容                                                         | 理由                                 |
| ------------------------ | ------------------------------------------------------------ | ------------------------------------ |
| **边界优先级**           | 先按转弯点切（转弯点是天然段边界，车本来就要停 5s 换向）     | 切在这里卡顿 = 0                     |
| **段长上限（时间预算）** | `MaxSegmentDurationSeconds`（默认 20s），段内格数 = `floor(预算 ÷ 该车直行耗时)` | 按时间而非格数——慢车/快车含义一致    |
| **超长直线截断**         | 单段直线超预算才在内部截断（3~4 格一段）                     | 兼顾流畅与安全                       |
| **预下发**               | `DeviceCapabilities.SegmentQueue` 为真时，车走完当前段 2/3 就发下一段 | 消除截断停顿                         |
| **停点选址**             | 截断点优先选视野开阔格（`SiteMap.PreferStopCells`）          | fail-safe 停车不挡视线，方便人工处置 |

**段长上限的真正依据是安全，不是效率**：

```
段长 = RCS 失联时车的最大失控行走距离
  30 格 @2s/格 ≈ 60s 失控窗口  ← 太长，前方有异常来不及干预
  10 格 ≈ 20s
   5 格 ≈ 10s
```

所以 `MaxSegmentDurationSeconds` 是现场安全评估参数，不是"越流畅越好"的性能参数。

**为什么不用担心"不拆会锁死几十个货位"**：见 §4.5——硬锁只有 1~2 格，整条 Route 是时间窗软预约；只有对向车必须等，而拆段也一样要等。

---

## 10. 与同事的接口契约（正式化）

| 你依赖                                                       | 同事提供                                                 | 单一真源 |
| ------------------------------------------------------------ | -------------------------------------------------------- | -------- |
| `IMapProvider.LoadLayerAsync(siteId, layer)` → `MapSnapshot` | DB 整层货位查询 + 版本号                                 | 地图事实 |
| `IVehicleStateProvider.GetAsync(rmsId)` → `VehicleState`（`LastConfirmedCell`） | 设备报文解析 + TTL 缓存；位置语义=最后确认格             | 车态事实 |
| `IVehicleEventPort.PositionChanged/TaskProgress/Faulted/Offline` | 心跳/报文解析 → 归一为内核语义事件（含厂家状态码映射）   | 事件入口 |
| `IVehicleCommandPort.DispatchRouteAsync/CancelRouteAsync`    | 按厂家协议拆段、发送、预下发、立即停                     | 指令下发 |
| `ITaskStore.ClaimAsync(taskId)` → atomic claim               | `UPDATE ... WHERE status=New AND version=...` + 租约     | 任务事实 |
| `ITaskStore.UpdateStatusAsync(taskId, from, to)`             | 显式迁移校验                                             | 任务状态 |
| `IResourceStore.AcquireAsync/ReleaseAsync/RenewAsync`        | Redis 或 DB 原子操作 + TTL                               | 锁事实   |
| `IConfigProvider.GetSiteMapAsync(siteId)`                    | SiteMap + VehicleModels + ChargingPolicy + EvasionConfig | 场地配置 |
| `IMetrics.Counter/Gauge/Timer`                               | SignalR / OpenTelemetry                                  | 可观测   |
| `IClock.UtcNow`                                              | 统一注入，仿真时可替换                                   | 时间     |

**内核侧不出现的词**：心跳、报文、字段名、Ack、厂家任务号、路程序列格式——出现即视为设计越界（§0.1 禁止清单 9）。

**你**：`IVehicleAdapter` 四向车实现（短期）+ AGV 实现（后期）；`PathPlanner`、`ResourceLease`、`WaitForGraph`、所有 Policy、`VehicleOrchestrator`。

---

## 11. 旧代码复用 / 淘汰清单（以新设计为参照）

| 旧文件                                  | 位置                     | 复用/改/淘汰                            | 新归宿                                    |
| --------------------------------------- | ------------------------ | --------------------------------------- | ----------------------------------------- |
| `CellLeaseService.cs`                   | 升序加锁思路             | 升级为                                  | `ResourceLease`                           |
| `VehicleRuntimeStore.cs`                | TTL 缓存思路             | 升级为                                  | `VehicleStateStore`（新增订阅事件）       |
| `BiRang.cs`：候选生成（母轨/跳轨）      | 逻辑                     | 参数化 + 抽离为                         | `FourWayEvasionGenerator`                 |
| `PLogicAlgorithm.cs:3991` 评分公式      | 框架                     | 参数化 + 修相向 bug →                   | `EvasionScorer` + `EvasionScoringWeights` |
| `RmsInstructionsScheduleCommandHandler` | 4652 行巨石              | 按 Orchestrator/Policy/Planner 拆       | 彻底淘汰                                  |
| `AStar.cs` + `AStarAlgorithmCore..cs`   | List 排序 + 共享搜索状态 | PriorityQueue + 独立状态 + 时间维预约 → | `PathPlanner`                             |
| `CheckDeathLock` + remark 切字符串      | 输入                     | 改为 ResourceLease 驱动 →               | `WaitForGraph`                            |
| `AutoBettey.cs` 充电策略                | 核心                     | 参数化 + 修配置键 bug →                 | `ChargingPolicy`                          |
| `AutoChangeLayerTaskCommandHandler.cs`  | 外部表互斥               | Resource 驱动 →                         | `ChangeLayerPolicy`                       |
| `DispatchPolicy`（旧 foreach 派车）     | 顺序                     | 代价矩阵 + 匈牙利 →                     | 新 `DispatchPolicy`                       |
| `CommonOption.cs`                       | 货位查询                 | 全部进 `MapSnapshot`                    | 淘汰（保留字典语义到 SiteMap）            |
| `CheckABBA.GetXiaoheiwuCellCode`        | 按层写死 + catch 空      | SiteMap.SpecialTags 里配置化 →          | 淘汰                                      |
| 写死坐标（35×30 / 12115 / 01-16-22 …）  | 全部                     | SiteMap + SpecialTags 替代 →            | 全淘汰                                    |

---

## 12. 分阶段落地（里程碑，不是工期）

> 每一步**旁路**运行，不影响现场。用回放基准比对；新旧两条链路并行跑出结果，一致才切。

### M1 基础抽象 + 回放基线（2-3 人日，可并行）

- `MapSnapshot` + `SiteMap` + `IVehicleAdapter`（四向车实现最小版）+ **两个端口契约（`IVehicleCommandPort`/`IVehicleEventPort`）的空实现/桩** + 回放框架。
- 从旧现场数据生成固定用例（1 条死锁链、3 个避让场景、5 段典型路径）。
- 验收：同一输入，MapSnapshot 查 Map 的次数为 0；用例跑通；端口桩能驱动回放（不接真设备）。

### M2 PathPlanner + ResourceLease + WaitForGraph

- PriorityQueue SIPP-lite；ResourceLease 持久化 + 时空租约（时间窗）+ 状态机（不自动释放）+ 有序申请；WaitForGraph 由 ResourceLease 驱动。
- 验收：18 车并发算路无串行瓶颈；WaitForGraph 检测与旧 remark 切字符串结果一致（用回放用例比对）；路口用例时间窗不重叠即双成功。

### M3 策略层（派车/避让/充电/换层）

- DispatchPolicy 代价矩阵；EvasionGenerator + Scorer 参数化；ChargingPolicy + ChangeLayerPolicy（Resource 驱动）。
- 验收：回放基准下，避让评分不下降；充电选车不重复触发；换层不再查外部表。

### M4 Orchestrator + 状态机

- 每车队列 + 批量 Claim + 事件驱动进度（`IVehicleEventPort`）+ 覆盖式下发（`IVehicleCommandPort`）；显式状态机 + 迁移表 + 指数退避。
- 验收：吞吐 ≥ "每车每拍都能推进"；回放基准下指令发送成功率一致。

### M5 DeadlockPolicy 四级解除

- Victim 评分；退让/重算/取消/人工；禁止生成 task100。
- 验收：回放基准死锁自动解除率 100%；压测 32 车无永久死锁。

### M6 灰度 + 对比 + 切换

- 新旧两条链路并行跑同一现场数据，每指令比对结果；一致率 ≥ 99% 才切新；旧链路保留 1 周作为回退通道。

### M7 AGV 适配（后期）

- `IVehicleAdapter.Agv`：连续坐标 + Lane 采样 + 原地转向；`AgvEvasionGenerator`。
- 验收：同一套 Orchestrator/Planner/Policy 跑四向车和 AGV 混合场景。

---

## 13. 可观测性（现在就要留口子）

- 每拍指标：算路耗时（P50/P95）、Claim 命中率、锁等待时长、重发次数、死锁环路检测次数、Victim 选择次数、避让评分分布。
- 每指令指标：从 New → Sent → Acked → Completed 的时间差、失败原因分布、重试次数。
- 每车指标：等待时长、空驶里程、载货占比、避让次数、死锁参与次数。
- 事件：路径生成、资源预约、死锁检测、Victim 选择、任务取消、人工介入。

指标用 `IMetrics` 上报 SignalR / OpenTelemetry，同事把它接进 Hangfire 监控面板或前端 Dashboard——你只负责把接口用起来。

---

## 14. 明确不做

- 全全局最优 CBS（复杂度太高，SIPP-lite + 优先级冲突消解够用）。
- WMS/WCS 中间表改造。
- PLC 协议与报文解析（两个端口由同事实现，内核不碰，见 §1.1）。
- 实时在线学习（拥堵权重先用静态 + 人工标定，跑起来再考虑）。
- 物理运动仿真（只做时间维预约，不做动力学）。

---

## 15. 后续

这份 v0.2 设计写完后，**下一步应该是开一次对齐会**：

1. 你把这份设计给同事看，钉死 §10 的接口契约（尤其 `IVehicleCommandPort` / `IVehicleEventPort` 两个端口：他能提供什么形态、`RouteId` 怎么映射、`Offline` 怎么判）。
2. 确认三件设备事实：`RoutingCapability`（四向车恒为 `FollowsPrescribedRoute`）、`SegmentQueue`（能否预收下一段）、位置上报周期（决定拍长量级）。
3. 然后落 M1（基础抽象 + 回放基线 + 端口桩），不碰任何现场逻辑，产出：MapSnapshot 不查库、回放用例跑通、端口桩能驱动回放。
4. M1 之后再讨论"旧代码怎么旁路接入"——现在改代码还太早。

---

## 16. 可扩展性评估（后续升级空间与改动量）

这套设计的核心价值是**把"易变的"和"稳定的"切开**，形成三层减震器：接口减震（`IVehicleAdapter` 隔离车型差异）、模块减震（Policy 独立）、数据减震（`Route`/`Resource`/`ReservationTable` 是标准结构）。后续 90% 的升级是加实现类，内核一行不改。

### 16.1 车型扩展（四向车 → AGV / 叉车 / 差速车）：改动最小

- **入口**：`IVehicleAdapter` 接口
- **做法**：加一个 `AgvAdapter : IVehicleAdapter`，实现 `PlanMove`/`GetDuration`/`Expand`/`CanEnterPose`/`Footprint`/`GenerateEvasionCandidates`。PathPlanner、DispatchPolicy、DeadlockPolicy、ResourceLease 全部零改动——它们只认 `IVehicleAdapter`，不认"四向车"。
- **唯一可能动内核的地方**：AGV 的 Footprint 转向包络可能超出单格（四向车换向在格内），`ReservationTable.IsFree` 需要按 Footprint 展开覆盖的所有格判定。这也在 `ReservationTable` 内部，对外接口不变。
- **改动量**：约 800 行新代码 + 车型配置 + 单测；**内核改 0~50 行**。

### 16.2 调度策略升级（更优派车 / 学习型避障）：中等，内核不动

- **入口**：`DispatchPolicy` / `EvasionPolicy` / `DeadlockPolicy` / `ChargingPolicy`
- **可升级项**：派车从匈牙利升级到拍卖/遗传/强化学习；避让评分从固定公式升级为在线学习权重；充电从阈值升级为预测性调度。
- **做法**：Policy 是独立模块，新策略实现同一个接口（`IDispatchPolicy`、`IEvasionPolicy`），配置或 DI 切换。PathPlanner/ResourceLease/Route 数据结构都不动——策略只消费 `Route` 和 `Resource`。
- **改动量**：每个新策略 500~1500 行；**内核改 0 行**。

### 16.3 路径算法升级（JPS / 全局 CBS / 时空 A* 增强）：中等，动内核可控

- **入口**：`IPathPlanner` 接口
- **可升级项**：SIPP-lite 升级为完整 SIPP；加 JPS 加速长直路；单算路冲突消解升级为全局 CBS；加时空 A* 多目标优化（时间+能耗+拥堵）。
- **做法**：新 Planner 类实现 `IPathPlanner`，接口不变。若上全局 CBS（多车联合优化），需改 Orchestrator 的"逐车 Plan"为"批量 Plan"——涉及调用方式变化，但接口形态仍是 `Plan(...) → Route`。
- **改动量**：新 Planner 2000~4000 行；**内核改 100~500 行**（主要是 Orchestrator 批量调用逻辑）。

### 16.4 规模化升级（18 车 → 100 车 / 多层多区域）：中等，性能优化为主

- **入口**：`MapSnapshot` / `ReservationTable` / `ResourceLease` 的实现内部
- **可能瓶颈**：`_cells` 字典在 100 车时内存和 IsFree 查询变慢 → 改稀疏表或区间树；ResourceLease 的 Redis 写入频次 → 批处理或本地缓存；MapSnapshot 按层加载在多层时内存过大 → LRU 只活跃层。
- **做法**：实现内部优化，对外接口（`TryAcquire`/`IsFree`/`GetCellMeta`）完全不变。
- **改动量**：每个模块优化 200~800 行；**接口改 0 行**。

### 16.5 硬件 / 协议扩展（新 PLC / 新传感器 / 新报文格式）：改动最小

- **入口**：`IVehicleEventPort`（适配层上报位置/进度/故障/掉线）、`VehicleStateStore`
- **做法**：报文格式、传感器数据结构只影响适配层——适配层归一成 `VehicleEvent` 后交给内核，调度内核不感知底层是西门子还是汇川、是 OPC UA 还是 Modbus、是心跳还是独立报文。
- **改动量**：适配层 300~800 行；**调度内核改 0 行**。

### 16.6 需要动内核的少数情况（提前知道边界）

不是所有升级都能"加代码"解决，下面这些会突破现有抽象：

| 升级场景                                | 突破的抽象                                                  | 改动量                             |
| --------------------------------------- | ----------------------------------------------------------- | ---------------------------------- |
| 多实例分布式协同（多台 RCS 管同一批车） | ResourceLease 目前单实例 + Redis 中心化；需分布式一致性协议 | 大，~30% 内核重写                  |
| 连续坐标 AGV（不再是格点地图）          | Pose 是 (x,y,θ) 连续值，MapSnapshot 的 cell 索引失效        | 大，MapSnapshot 重做连续地图       |
| 车车协同（多车编队、协同搬运）          | Route 从单车路径变多车协同路径，Reservation 关联多 Owner    | 中偏大，Route/Reservation 结构扩展 |

**判断标准**：新需求能 fit 进 `IVehicleAdapter`/`IPathPlanner`/`IResourceLease` 三个接口 → 加实现类；fit 不进去（坐标体系变了等）→ 动内核。

### 16.7 为什么改动可控

三层减震器决定了扩展边界：

1. **接口减震**：`IVehicleAdapter` 隔离车型差异，调度内核不感知"四向"还是"AGV"
2. **模块减震**：Policy 独立，派车/避让/充电策略换了不影响内核
3. **数据减震**：`Route`/`Resource`/`ReservationTable` 是标准数据结构，新旧策略都消费同一套

对比旧项目：避让逻辑写在 `RmsInstructionsScheduleCommandHandler` 的 Send 管线里，路径算法写在 `AStar.cs` 的共享节点状态里，调度和通讯混在一个 Handler 里——换避让策略要改 Handler，换车型要改 A*，换 PLC 要改 Handler+A*+避让。改一处动四处，就是没有这三层减震的结果。

---

## 17. 跨层统一搜索设计（换层从特殊逻辑到算法自动处理）

### 17.1 当前设计的问题：换层被特殊化了

#### 现状（分段算路 + 特殊策略拼接）

```
车要从 (层1, 3,5) 到 (层3, 20,5)
  ↓
ChangeLayerPolicy 特殊处理：
  ① PathPlanner 在层1算路到换层口 (层1, 10,10)
  ② Acquire 提升机 Elevator#1
  ③ 等待提升机 → 到层3
  ④ Release 提升机
  ⑤ PathPlanner 在层3从 (层3,10,10) 算路到 (层3,20,5)
```

#### 四个问题

1. **路径非全局最优**：分段算路只看"当前层到最近换层口"，可能选了近换层口但目标层出口离终点远，整体路径反而更长
2. **提升机排队无法全局优化**：ChangeLayerPolicy 只看当前层提升机状态，不知道层2/层3 也有车在等同一台提升机
3. **特殊逻辑膨胀**：跨层避让、跨层充电、跨层死锁——每种"跨层"场景都要加一段特殊代码
4. **死锁风险**：层内锁和层间锁是两套申请路径，容易出现"我等你的层内锁，你等我的层间锁"

### 17.2 设计调整：把 Z 纳入 PathPlanner 统一搜索

#### 核心思路

PathPlanner 状态从 `(cellIdx, t)` 扩展为 `(cellIdx, layer, t)`，`IVehicleAdapter.Expand` 增加"换层邻居"：

```
当前 Pose = (layer=1, x=10, y=10) 是换层口
  ↓
Expand 返回：
  同层邻居：(1, 11, 10) / (1, 9, 10) / (1, 10, 11) / (1, 10, 9)  ← 直行
  换层邻居：(2, 10, 10) / (3, 10, 10)  ← ChangeLayer 动作，代价=换层耗时，Needs=[Elevator#1]
```

A* 会自己权衡"在层1绕远路" vs "换层走近路"——**换层不再是特殊策略，而是一个普通的搜索动作**。

### 17.3 需要调整的五个地方

#### 1. MapSnapshot：从单层到跨层查询

当前 `Get(layer)` 只返回一层快照。换层搜索需要跨层查格子：

```csharp
// 当前（单层）
MapSnapshot Get(int layer);

// 调整（跨层懒加载）
CellMeta GetCellMeta(int layer, int x, int y);          // 内部按需加载 layer 的快照，有缓存
IReadOnlyList<int> GetReachableLayers(int layer, int x, int y);  // 该换层口可达哪些层
bool IsChangeLayerPort(int layer, int x, int y);         // 是不是换层口
```

**关键设计**：不能一次加载所有层（内存爆炸）。`GetCellMeta(layer, x, y)` 内部用 `ConcurrentDictionary` 缓存已加载的层快照，算路遇到换层口才按需加载目标层。大多数路径不换层，懒加载省内存。

#### 2. IVehicleAdapter.Expand：增加换层分支

`MoveAction.ChangeLayer` 已在 §2.3 定义，现在让 Expand 真正返回换层邻居：

```csharp
public IEnumerable<MoveOption> Expand(MapSnapshot map, ReservationTable rt, Pose pose, Pose? goal) {
    // ===== 同层邻居（直行/换向）=====
    foreach (var dir in AllowedDirs(pose)) {
        var next = pose.Move(dir);
        if (map.CanEnterPose(next, loaded) && rt.IsFree(next.Layer, next.CellIdx, t+straightTicks))
            yield return new MoveOption(next, ActionCost(MoveStraight), needs: [], MoveStraight);
    }

    // ===== 换层邻居（如果当前格子是换层口）=====
    if (map.IsChangeLayerPort(pose.Layer, pose.X, pose.Y)) {
        foreach (var targetLayer in map.GetReachableLayers(pose.Layer, pose.X, pose.Y)) {
            var elevator = Resource.Elevator(pose.Layer, pose.X, pose.Y);  // 这个换层口的提升机
            var changeAction = new MoveAction.ChangeLayer(pose.Layer, targetLayer);
            var ticks = GetDuration(changeAction).Ticks;  // 换层耗时（10秒+）

            if (rt.IsFreeGlobal(elevator, t, t+ticks)) {  // 提升机在我用的时间段空闲
                yield return new MoveOption(
                    Next: pose with { Layer = targetLayer },
                    Cost: ActionCost(changeAction),
                    Needs: [elevator],
                    Action: changeAction);
            }
        }
    }
}
```

**提升机资源已支持时间窗**（§4.2），换层邻居的 `Needs=[Elevator]` 会在 `TryAcquireRoute` 时一并申请——**提升机排队由 ResourceLease 天然处理，不需要 ChangeLayerPolicy 特殊排队**。

#### 3. ReservationTable：key 要带 layer

当前 `_cells[cellIdx][t]` 默认同层。换层后 cellIdx 可能跨层冲突（层1 的 cellIdx=42 和层3 的 cellIdx=42 是不同格子）：

```csharp
// 当前
SortedDictionary<int, Dictionary<int, Reservation>> _cells;  // cellIdx → t

// 调整
SortedDictionary<(int Layer, int CellIdx), Dictionary<int, Reservation>> _cells;
// 或者分层存储
Dictionary<int, SortedDictionary<int, Dictionary<int, Reservation>>> _layerCells;
```

#### 4. PathPlanner 状态空间扩展

```csharp
// 当前
record SearchNode(int CellIdx, int T);

// 调整
record SearchNode(int Layer, int CellIdx, int T);
```

关闭列表 `HashSet<(Layer, CellIdx, T)>`，启发式函数 `h = Manhattan(pose, goal)` 要考虑层差（层差 × 换层代价）。

**性能考量**：状态空间理论上是原来的 N 倍（N=层数），但换层口数量少，Z 方向分支很窄，A* 实际搜索量增加有限。换层启发式代价设高一点，避免无谓换层。

#### 5. ChangeLayerPolicy 降级（从"控制器"变"偏好策略"）

```csharp
// 当前：硬切分段算路
// 降级后：只提供偏好，不控流程
public interface IChangeLayerPolicy {
    // 选换层口的偏好（给 PathPlanner 当启发式权重，不是硬约束）
    double ChangeLayerPreference(Pose from, int targetLayer);
    // 是否允许换层（低电量车、故障车不允许）
    bool CanChangeLayer(VehicleState v, int targetLayer);
}
```

ChangeLayerPolicy 不再直接调用 PathPlanner 分段算路，而是给 PathPlanner 提供"换层代价加成"——A* 会自然选择总成本最低的方案。

### 17.4 预留接口清单（当前不改实现，先留口子）

| 接口                      | 当前状态       | 预留调整                                                     |
| ------------------------- | -------------- | ------------------------------------------------------------ |
| `MapSnapshot.Get(layer)`  | 单层           | 加 `GetCellMeta(layer,x,y)`、`IsChangeLayerPort`、`GetReachableLayers` |
| `IVehicleAdapter.Expand`  | 只返回同层邻居 | 加换层分支（默认不启用，用配置开关）                         |
| `MoveAction.ChangeLayer`  | 已定义（§2.3） | 直接用                                                       |
| `ReservationTable._cells` | cellIdx → t    | key 扩展为 (layer, cellIdx)                                  |
| `SearchNode`              | (CellIdx, T)   | 扩展为 (Layer, CellIdx, T)                                   |
| `ChangeLayerPolicy`       | 硬切分段算路   | 降级为偏好策略接口                                           |

### 17.5 过渡方案（四阶段平滑升级）

```
阶段 1（当前）：保留 ChangeLayerPolicy 特殊逻辑，PathPlanner 单层算路
    ↓
阶段 2（接口预留）：MapSnapshot 加跨层查询方法，Expand 加换层分支但默认关闭
    ↓  不影响现有功能，只是多了几个未启用的方法
阶段 3（启用统一搜索）：
    - 配置开关打开 Expand 的换层分支
    - PathPlanner 状态扩展为 (Layer, CellIdx, T)
    - ChangeLayerPolicy 降级为偏好策略
    - 回放基准验证：统一搜索的路径总代价 ≤ 分段算路
    ↓
阶段 4（优化）：多提升机并行、跨层避让、跨层充电自动处理
```

**关键**：阶段 2 是零风险的——只是加了几个方法和未启用的分支，不改变任何现有行为。阶段 3 用开关切换，出问题立刻回退到阶段 1。

### 17.6 设计决策：提升机是"资源"不是"通道"

统一搜索后，提升机仍然是 **Resource（独占时间窗）**，不是"通道"。理由：

- 提升机物理上同一时刻只能一台车用 → 必须是独占资源
- 作为 Resource 后，`TryAcquireRoute` 天然处理多车排队 → 不需要 ChangeLayerPolicy 特殊排队
- 换层口是 **SpecialPoint（特殊格子）**，PathPlanner 识别它并展开换层邻居

这个决策和现有设计一致（§4.1 ResourceType 已有 Elevator），不需要改资源模型。

### 17.7 收益与风险

| 收益                                    | 风险                                          |
| --------------------------------------- | --------------------------------------------- |
| 换层路径全局最优（A* 自动选最优换层口） | 状态空间变大，需控制搜索深度                  |
| 提升机排队由 ResourceLease 天然处理     | 多车同时抢同一提升机时，Commit 冲突率可能上升 |
| 跨层避让/充电/死锁自动统一处理          | 换层耗时预测不准时，时间窗可能冲突            |
| 消除 ChangeLayerPolicy 的特殊逻辑膨胀   | 需新增跨层 MapSnapshot 缓存管理               |
| 死锁路径统一（层内锁+层间锁一套申请）   |                                               |

**验证方式**：阶段 3 用回放基准对比"分段算路" vs "统一搜索"，路径总代价应 ≤ 分段算路，死锁率不上升。

---

## 18. 修订记录

### v0.2（本次修订）

| #    | 主题                 | 结论                                                         | 落点                 |
| ---- | -------------------- | ------------------------------------------------------------ | -------------------- |
| 1    | 单一真源             | 展开为 7 个多源事实 + 12 项真源表 + 7 条红线                 | §0.3                 |
| 2    | MapSnapshot 版本号   | **整体 BuildId**，无 per-cell 版本；变化即整体重建；`GetByBuildId` 仅回放用 | §2.2                 |
| 3    | 批量派车 vs 多车算路 | 三层概念：层次 2（派车，需同 BuildId）／层次 3（每车算路，各自最新） | §2.4                 |
| 4    | 时空锁 vs 空间锁     | 路口是普通格子（时间片竞争），Cell 租约升级为时间窗；纯空间锁会把预约收益吃在 Commit 那一步 | §3、§4.2             |
| 5    | 租约生命周期         | **永不自动释放**；TTL 只触发 Suspect 告警；唯一正常释放 = 位置事件确认车已离开 | §4.3                 |
| 6    | 动作耗时模型         | 删除 0.2 魔法数；`Cost = Duration`；三层配置（全局拍长 → 型号耗时 → 单车 `TimingMultiplier`） | §2.1、§2.3、§3.1     |
| 7    | 可扩展性评估         | 五大升级方向 + 需动内核的边界 + 三层减震器                   | §16                  |
| 8    | 跨层统一搜索         | `(cellIdx, layer, t)` 状态空间，换层成为普通动作，四阶段平滑升级 | §17                  |
| 9    | 通信范式对齐         | **通信不进内核**：内核与适配层分界、两个端口（Command/Event）、能力声明（Routing/SegmentQueue） | §1.1~§1.3、§2.3、§10 |
| 10   | 位置语义             | 条码模型下位置 = `LastConfirmedCell`，天然滞后一格；滑动窗口租约从"可选"升为"必需"，新增"推断占用" | §4.5、§4.6           |
| 11   | 下发粒度 vs 锁定粒度 | 解耦：硬锁 1~2 格，时间窗软预约；拆段是 fail-safe 安全参数，不是资源占用参数 | §4.5、§9.4           |
| 12   | 安全边界             | 四层防线（规划 → 校正 → 执行复核 → 硬件回路）；RCS 不兜底硬件安全，只做急停响应与隔离 | §4.6                 |

### v0.1

初版：原则与禁止清单、SiteMap/MapSnapshot、PathPlanner + 预约表、ResourceLease、死锁、状态机、避让、策略、Orchestrator、接口契约、复用淘汰清单、里程碑。