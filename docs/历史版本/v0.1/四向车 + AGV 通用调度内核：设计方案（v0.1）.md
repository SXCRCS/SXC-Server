# 四向车 + AGV 通用调度内核：设计方案（v0.1）

> 只做**算法与调度内核**。WMS/WCS 对接、PLC 网关、Hangfire、前端、框架基础设施——交给同事。
> 本方案前置"禁止清单"——上一个项目踩过的坑，在设计层直接堵死；然后给出**车型无关的核心抽象**，四向车是第一个实现，AGV 以插件接入。

---

## 0. 设计原则（先把坑堵上）

### 0.1 禁止清单（违反任何一条，直接回到设计阶段）

| 禁止                                                         | 旧项目代价                             | 本方案替代                                                   |
| ------------------------------------------------------------ | -------------------------------------- | ------------------------------------------------------------ |
| 进程内静态锁（`SemaphoreSlim _global/_layer/_claim`）做跨拍互斥 | 多实例部署各自为政、重启后锁泄漏       | 统一持久化租约（见 §4）                                      |
| 算路时查库（每个点 `GetCellFromZXY` × N）                    | 一轮算路 DB 100+ 次，18 台车排队到秒级 | MapSnapshot 一次加载、按版本缓存（见 §2）                    |
| 搜索状态（G/F/Parent）存在共享节点上                         | 多车并行算路互相污染、不可重入         | Planner 内部独立搜索状态                                     |
| 写死场地尺寸/坐标/避让步数（35×30、8/11/20 步、12115）       | 换场地直接炸                           | SiteMap 按 SiteId 配置（见 §2）                              |
| 文本切字符串（remark `"路径上有其他车辆"` + `"车号："`）做业务输入 | 文案一改死锁检测失效、不可国际化       | 结构化 wait-for 记录（见 §5）                                |
| catch 空实现 + 暗状态（6、66、994）                          | 现场卡死无日志、重发链断在 status=6    | 显式状态机 + 迁移表 + 超时兜底（见 §6）                      |
| 避让评分硬编码系数（pathSteps*2、相向+200） + 无标定         | 调参全靠现场蹲                         | 参数化 + 回放基准（见 §7）                                   |
| Send 管线内 20+ 次分散查库（算路/查车/查任务/查货位）        | 一拍算完要 5–10s，吞吐打满前先超时     | 一次装载快照、热路径只读内存                                 |
| 避让/充电/换层混在派车 foreach 里                            | 改一处动四处、优先级打架               | 各自独立策略模块，通过 ResourceLease 与 Planner 交互（见 §8） |
| "算出路就当成功"                                             | 路径中途被别人占 → 现场堵              | 搜索时带预约表（见 §3）                                      |

### 0.2 核心原则

1. **单一真源**（§0.3 展开详解，这是所有 bug 的根因与第一道护栏）
2. **车型无关的内核**：路径、资源、预约、调度策略、死锁检测都是 Pose/Resource 层面的，四向车（格点+四向）只是 `IVehicleAdapter` 的第一个实现，AGV 加进来不改内核一行。
3. **资源比路径先锁**：任何"要进某块区域"的意图，先登记预约（ResourceLease），再算路。搜索时看到的是"带预约表的地图"，不是"别人当前在哪"。
4. **并行优先**：同车串行（避免指令互斥），跨车并行（算路、避让、充电选车），层锁只保护真实共享资源（提升机、换层口）。
5. **预防 > 解除**：死锁靠资源有序申请 + 环路实时检测预防，解除只做最后兜底；避让靠预测性让路，不让它堵了再处理。
6. **可验证先于可上线**：设计里就留好回放入口——用旧现场数据固定算路/避让/死锁链做基准，任何改动先跑基准。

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
| cell 当前是否被某车实际占据（物理位置）  | `IVehicleStateStore`                                | PLC 帧事件（同事提供）                         | `IVehicleAdapter.CanEnterPose`       | 内存 TTL；版本号每次 Publish +1                              |
| cell 当前是否被预约（算出路后先锁）      | `ResourceLease`                                     | `PathPlanner.Plan` 采纳后 Orchestrator Acquire | `ReservationTable.IsFree` + 死锁扫描 | 持久化 Redis/DB，带 Owner/ExpiresAt/TTL 自动释放             |
| 全局资源（提升机/换层口/充电位）是否可用 | `ResourceLease`                                     | 同上                                           | `Route.Needs` Acquire 前检查         | 同上                                                         |
| 车当前状态（位置/电量/故障/载货）        | `IVehicleStateStore`                                | PLC 帧事件                                     | Orchestrator、Policy                 | 内存 TTL                                                     |
| 车被分配了什么任务                       | `TaskStore.GetTasksByRms`                           | DispatchPolicy 认领 → 写入                     | Orchestrator、Policy                 | 乐观版本号，claim 用 `UPDATE ... WHERE status=New AND version=...` |
| 任务状态（New/Running/Completed/...）    | `TaskStore`                                         | 显式迁移（Orchestrator + 状态机）              | 所有地方                             | 状态机迁移表校验，非法迁移拒绝                               |
| 指令状态（New/Sent/Acked/...）           | `TaskStore`                                         | 显式迁移                                       | 所有地方                             | 同上                                                         |
| 一条 Route 的锁集合                      | `Route.Reservations`                                | `PathPlanner.Plan` 输出                        | Orchestrator Acquire 用              | 由 Route 构造时一次性产出，不事后拼                          |
| 死锁链（wait-for 图）                    | `WaitForGraph`                                      | ResourceLease 的 Add/Release 事件              | DeadlockPolicy                       | 内存实时维护，不自造                                         |
| 场地尺寸/避让半径/充电参数               | `SiteMap`（通过 `IConfigProvider.GetSiteMap` 加载） | 同事维护配置                                   | Policy + IVehicleAdapter             | SiteId 隔离，变更后整体 reload                               |
| PLC 车帧内容                             | `IVehicleStateStore`（事件）                        | 同事的 PLC 网关                                | Orchestrator.OnAcked                 | 事件本身                                                     |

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
│            外部依赖（同事负责，你只依赖接口）          │
│  IMapProvider  IVehicleStateProvider  ITaskStore       │
│  IResourceStore  IConfigProvider  IPlcGateway           │
│  IMetrics  IClock                                      │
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
- 时钟 → `IClock`（注入，便于仿真）

**四向车适配层**：在 `IVehicleAdapter` 之上，提供格点邻居生成、四方向转弯代价、子母轨判定、跳轨候选生成。AGV 用另一个 Adapter，连续坐标 + 任意朝向 + 车体尺寸避障。

---

## 2. 场地模型 SiteMap + MapSnapshot

### 2.1 SiteMap（可变、低频）

```csharp
public class SiteMap {
    public Guid SiteId { get; init; }
    public int Width { get; init; }    // max x
    public int Height { get; init; }    // max y
    public int LayerCount { get; init; }
    public List<Region> Regions { get; init; }        // 出库口 / 入库口 / 避让区 / 充电区 / 安全区 …
    public List<SpecialPoint> SpecialPoints { get; init; }  // 跳轨点 / 单向路 / 不能停车 / 小黑屋 …
    public List<ChargingStation> ChargingStations { get; init; }
    public List<Elevator> Elevators { get; init; }
    public EvasionConfig EvasionConfig { get; init; }  // 母轨搜索半径、候选降级链、最大步数 …
}
```

**单一真源**：全部字段来自 DB 或配置文件，按 `SiteId` 加载一次；任何模块想知道"避让半径是多少"，**必须**从 `SiteMap.EvasionConfig` 读，不允许自己再去查字典。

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

T3  PLC 帧：车 5 到达 A 货位，触发卸货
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

    // 给定 Pose，返回下一步可达的 Pose 集合 + 代价 + 需要的 Resource
    IEnumerable<MoveOption> Expand(MapSnapshot map, ReservationTable rt, Pose pose, Pose? goal);
    double TurnCost(Direction from, Direction to);
    bool CanEnterPose(MapSnapshot map, Pose pose, bool loaded);
    IEnumerable<Pose> GenerateEvasionCandidates(MapSnapshot map, Pose pose, SiteMap site);  // 车型专属
}

public record MoveOption(Pose Next, double Cost, Resource[] Needs);
```

**四向车实现**：

- `Expand`：四方向邻居，转弯代价 0.2，方向位由 `MapSnapshot.AllowedDirs` 裁剪。
- `GenerateEvasionCandidates`：母轨原点搜索 + 上下货位候选 + 跳轨降级（这就是 `BiRang.GetHaveTaskRmsEvasionRoad*` 的归宿）。
- `CanEnterPose`：满载不能进有货货位 / 预约中的货位，空车可以进所有 Road。

**AGV 实现**：

- `Expand`：连续坐标采样，沿 lane path 前进，转弯代价小，原地转向看车型。
- `CanEnterPose`：满载受货区类型限制，空车同。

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
        await _plc.SendAsync(instr);
        await WaitAck(instr);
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

### 3.1 预约表 ReservationTable（时间维）

```csharp
public class ReservationTable {
    // 每 cell，每个时间戳有哪些车占用
    SortedDictionary<int, Dictionary<int, Reservation>> _cells; // cellIdx → t → Reservation
    // 全局禁止：提升机/换层口/充电位的时间窗
    SortedDictionary<Resource, Reservation> _global;

    void Reserve(int cellIdx, int fromT, int toT, Reservation r);
    bool IsFree(int cellIdx, int t);
    void Commit();    // 规划成功后把整个 Route 的预约写入 ResourceLease
    void Abort();     // 规划失败清理本地预约
}

public record Reservation(int RmsId, int Priority);
```

**为什么要时间维**：旧代码"算出路被别人占"的根因是只看"当前谁在那"，不看"几秒后谁会在那"。预约表把这个变成搜索的一部分，天然避免冲突。

### 3.2 PathPlanner 接口

```csharp
public interface IPathPlanner {
    Route Plan(MapSnapshot map, ReservationTable rt,
               IVehicleAdapter vehicle, Pose start, Pose goal, int priority);
}
```

**输出 Route**：

```csharp
public record Route(
    List<Pose> Poses,         // 路径点
    List<(int CellIdx, int t, int t2)> Reservations,  // 需要持有的时间窗
    List<Resource> Needs,     // 提升机/换层口等全局资源
    double TotalCost,
    bool Success,
    string FailReason);
```

**实现 SIPP-lite**：

- 状态空间 `(cellIdx, t)`，起点 t = 当前时间 + 预测运动时间。
- 邻居展开由 `IVehicleAdapter.Expand` 决定，不写死四向。
- 预约表 `IsFree` 是硬约束，冲突绕行。
- 等待动作 = 原地不动 + 时间推进一格，代价由 `policy.WaitCost` 配置。
- 开放表 `PriorityQueue<(FScore, Node)>`；节点内部有独立 `GScore/Parent`，**绝对不回写 `MapSnapshot` 的 `CellMeta`**。
- 关闭列表用 `HashSet<(cellIdx, t)>`，避免重复入队。

**为什么不用全局 CBS**：CBS 复杂度 O(N!·4^N)，先做"时间维 + 优先级冲突消解 + 关键通道轻量 CBS"，18 车足够；规模化再升级。

---

## 4. 资源租约 ResourceLease

### 4.1 资源类型

```csharp
public enum ResourceType { Cell, Elevator, ChangeLayerPort, ChargingStation, ZoneLock }
public record Resource(ResourceType Type, int SiteId, int Layer, int X, int Y);
```

四向车的 `CellLeaseService`（`CellLeaseService.cs`）只覆盖 `Cell`，现在扩展成统一入口。

### 4.2 租约

```csharp
public record Lease(
    Guid LeaseId,
    Resource Resource,
    int OwnerRmsId,
    int Priority,
    DateTime AcquiredAtUtc,
    DateTime ExpiresAtUtc,
    string Reason);          // 对应哪条 Route / 哪步任务
```

**操作**：

- `TryAcquire(IReadOnlyList<Resource> resources, int rmsId, TimeSpan ttl)`：按全局有序 key 排序后逐个申请，避免 ABBA。任何一个失败 → 全部释放 + 报 `Conflict{ conflictResource, conflictOwner }`。
- `Release(Guid leaseId)`：幂等（租约不存在也返回成功）。
- `Renew(Guid leaseId, TimeSpan ttl)`：心跳；TTL 到期自动释放（`IResourceStore` 实现，内存 + Redis 或纯 Redis，多实例安全）。
- `ListActive()`：供死锁检测扫描。

**全局有序 key**：`ResourceType → SiteId → Layer → X → Y`，任何模块申请锁都必须先排序；这就是旧 `CellLeaseService` 里升序加锁的升级。

### 4.3 与 Route 的关系

`PathPlanner.Plan` 返回的 `Route.Reservations` 已经按时间窗列好了每个 cell 的占用区间；在 Route 被 Orchestrator 采纳时，Orchestrator 调用 `ResourceLease.TryAcquire`（一次拿整条 Route 需要的资源），成功才开始发送指令。这一步失败 → 路径作废、重新规划。

**这解决了"算出路被别人占"的根因**——算路时看的是带预约表的地图，发指令前再确认一次租约，不会出现"有人捷足先登"。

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

- PLC 帧到达 → 事件 → 更新 `VehicleStateStore` → 触发 `Orchestrator.OnVehicleAcked(instructions_no)`。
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

### 7.3 回放基准

- 从旧现场抓：30×20/8 车，固定车轨迹、固定任务链 → 跑 `PathPlanner` + `EvasionGenerator` + `Scorer` → 输出路径、避让选择、死锁链。
- 任何改动先跑基准，评分下降 / 避让选择变化 / 死锁率上升 → 拒绝合并。

---

## 8. 策略模块（派车、充电、换层）

### 8.1 DispatchPolicy（派车）

> 本节是 §2.4 层次 2「批量派车」的具体实现。**同 BuildId 保障**（所有候选车共用 `snap = cache.Get(layer)` 一次拿到的快照引用）是公平选车的前提，详见 §2.4.2。

- 输入：待分配任务集 `T` + 可用车辆集 `V`（从 `VehicleStateStore` 读）+ 同层 `MapSnapshot`（从 `MapSnapshotCache.Get(layer)` 拿一次，后续所有算路共用）。
- 输出：`task → vehicle` 匹配。
- 代价矩阵 `C[i][j] = 空驶距离·w1 + 起始区域拥堵·w2 + 电量不足罚分·w3 + 同层 bonus + 紧急度 bonus`。
- 分配：匈牙利或拍卖，按任务紧急度批量，支持重派（某台车被抢占时整组重算）。
- 分配后批量 Acquire 所有选中车辆的起点锁 → 成功则下发任务，失败则整组重跑。
- **四向车/AGV 统一**：代价矩阵不关心车型，只关心 Route 和 Resource。

### 8.2 ChargingPolicy（充电）

- 触发条件：`battery ≤ threshold` + `预计续航 < 到最近充电位的距离·consumptionRate`。
- 选充电位：SiteMap.ChargingStations 按当前层优先、空闲优先、排队最少优先；充电位是 Resource，通过 ResourceLease 预约。
- 选车：空闲优先、低电量优先、非紧急任务优先。
- 任务类型 97/98/99 → `TaskKind.ChargeStart/ChargeEnd/Charge`，**删除散落的 switch 硬编码**。
- **充电配置键读错 bug** → 配置先加载到 `SiteMap.ChargingPolicy`，所有读配置走这里。

### 8.3 ChangeLayerPolicy（换层）

- 提升机是 Resource；换层口是 Resource。
- "同一时刻只有一台车换层" → 由 `ResourceLease.TryAcquire(elevator)` 自然保证，不再靠 `interfaceService.SyncOutput("WMS", "LoadChangeLayer", …)` 查外部表。
- 选车：电量 ≥ `SiteMap.ChangeLayerPolicy.MinBattery`、当前层任务饱和、目的地层空闲、无故障、无紧急任务。
- 失败（提升机超时）→ ResourceLease 超时自动释放，Victim 选择重试。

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

---

## 10. 与同事的接口契约（正式化）

| 你依赖                                                       | 同事提供                                             | 单一真源 |
| ------------------------------------------------------------ | ---------------------------------------------------- | -------- |
| `IMapProvider.LoadLayerAsync(siteId, layer)` → `MapSnapshot` | DB 整层货位查询 + 版本号                             | 地图事实 |
| `IVehicleStateProvider.GetAsync(rmsId)` → `VehicleState`     | PLC 帧解析 + TTL 缓存                                | 车态事实 |
| `IVehicleStateStore` 订阅事件                                | PLC 到达 → Publish                                   | 事件入口 |
| `ITaskStore.ClaimAsync(taskId)` → atomic claim               | `UPDATE ... WHERE status=New AND version=...` + 租约 | 任务事实 |
| `ITaskStore.UpdateStatusAsync(taskId, from, to)`             | 显式迁移校验                                         | 任务状态 |
| `IResourceStore.AcquireAsync/ReleaseAsync/RenewAsync`        | Redis 或 DB 原子操作 + TTL                           | 锁事实   |
| `IConfigProvider.GetSiteMapAsync(siteId)`                    | SiteMap + ChargingPolicy + EvasionConfig             | 场地配置 |
| `IPlcGateway.SendAsync(rmsId, cmd)` → Ack/Timeout            | PLC 协议封装                                         | 指令下发 |
| `IMetrics.Counter/Gauge/Timer`                               | SignalR / OpenTelemetry                              | 可观测   |
| `IClock.UtcNow`                                              | 统一注入，仿真时可替换                               | 时间     |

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

- `MapSnapshot` + `SiteMap` + `IVehicleAdapter`（四向车实现最小版）+ 回放框架。
- 从旧现场数据生成固定用例（1 条死锁链、3 个避让场景、5 段典型路径）。
- 验收：同一输入，MapSnapshot 查 Map 的次数为 0；用例跑通。

### M2 PathPlanner + ResourceLease + WaitForGraph

- PriorityQueue SIPP-lite；ResourceLease 持久化 + TTL + 有序申请；WaitForGraph 由 ResourceLease 驱动。
- 验收：18 车并发算路无串行瓶颈；WaitForGraph 检测与旧 remark 切字符串结果一致（用回放用例比对）。

### M3 策略层（派车/避让/充电/换层）

- DispatchPolicy 代价矩阵；EvasionGenerator + Scorer 参数化；ChargingPolicy + ChangeLayerPolicy（Resource 驱动）。
- 验收：回放基准下，避让评分不下降；充电选车不重复触发；换层不再查外部表。

### M4 Orchestrator + 状态机

- 每车队列 + 批量 Claim + 事件驱动 Ack；显式状态机 + 迁移表 + 指数退避。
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
- PLC 协议与帧解析（PlcGateway 接口留给同事）。
- 实时在线学习（拥堵权重先用静态 + 人工标定，跑起来再考虑）。
- 物理运动仿真（只做时间维预约，不做动力学）。

---

## 15. 后续

这份 v0.1 设计写完后，**下一步应该是开一次对齐会**：

1. 你把这份设计给同事看，钉死 §10 的接口契约（同事要提供什么，你要依赖什么）。
2. 然后先落 M1（基础抽象 + 回放基线），这一步不碰任何现场逻辑，产出就两个：MapSnapshot + 回放框架。
3. M1 之后再讨论"旧代码怎么旁路接入"——现在改代码还太早。