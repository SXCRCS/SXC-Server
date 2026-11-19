# WCS 与通用调度内核对接指南

> 本文档面向 WCS 框架开发者，说明 **WCS / 适配器层 / 内核 / Contracts** 四层之间的依赖关系、WCS 侧需要实现的接口、以及完整的调用链路。与内核设计方案保持一致，但只聚焦"WCS 需要做什么"。

---

## 1. 四层架构总览

```
┌─────────────────────────────────────────────────────┐
│  Scheduling.Contracts （稳定，NuGet 引用）           │
│  纯类型 + 接口，零外部依赖                           │
│  Pose / Cell / Resource / Route / Reservation      │
│  IVehicleAdapter（车型语义接口）                     │
│  IVehicleCommandPort / IVehicleEventPort             │
│  ISegmentPermitPort / 所有枚举                       │
└────────────────┬────────────────────────────────────┘
                 ▲
                 │ 引用
┌────────────────┴────────────────────────────────────┐
│  Scheduling.Kernel （稳定，NuGet 引用）               │
│  路径规划、资源租约、死锁检测、派车策略、执行期编排    │
│  实现 ISegmentPermitPort（段许可服务端）              │
│  等待外部注入：IVehicleCommandPort /                  │
│  IVehicleEventPort / IVehicleAdapter / 6 个 Provider │
└────────────────┬────────────────────────────────────┘
                 ▲
                 │ 项目代码引用
┌────────────────┴────────────────────────────────────┐
│  项目.Adapters （每个项目不同，不发布）               │
│  实现 IVehicleAdapter：FourWayAdapter / AgvAdapter   │
│  实现 IVehicleCommandPort：TCP / WIFI / 串口下发     │
│  实现 IVehicleEventPort：硬件报文 → Kernel 事件归一   │
└────────────────┬────────────────────────────────────┘
                 ▲
                 │ 项目代码引用
┌────────────────┴────────────────────────────────────┐
│  项目.WCS （每个项目不同，不发布）                    │
│  实现 Kernel 需要的 6 个 Provider（见 §3）            │
│  注册适配器实现进 DI 容器                              │
│  调 KernelFacade 派车                                 │
│  对接 WMS 业务                                        │
└─────────────────────────────────────────────────────┘
```

**核心原则**：
- Contracts 和 Kernel 是**稳定基础设施**，所有项目共用，不修改、不发布新版本（除非内核升级）
- 项目.Adapters 和项目.WCS 是**项目代码**，每个项目不同，由实施团队写
- WCS 不应该也不需要修改 Contracts 或 Kernel 的任何一行代码

---

## 2. 三层接口：谁定义、谁实现、谁调用

### 2.1 Kernel 等外部注入的接口（Contracts 定义，项目.Adapters 实现，Kernel 调用）

| 接口 | 谁实现 | 谁调用 | 职责 |
|---|---|---|---|
| `IVehicleAdapter` | 项目.Adapters（每个车型一套） | Kernel | 车型语义：Expand 邻居、GetDuration 耗时、Footprint 占格、GenerateEvasionCandidates 避让候选 |
| `IVehicleCommandPort` | 项目.Adapters（每套硬件协议一套） | Kernel | 下行命令：DispatchRouteAsync、CancelRouteAsync |
| `IVehicleEventPort` | 项目.Adapters（每套硬件协议一套） | 项目.Adapters 发布，Kernel 订阅 | 上行事件：PositionChanged、TaskProgress、Faulted、Offline |
| `ISegmentPermitPort` | **Kernel 自己实现** | 项目.Adapters 每段下发前调用 | 段许可门控：Grant / GrantTruncated / Hold 三态签发 |

### 2.2 Kernel 等外部注入的 Provider（Kernel 定义，项目.WCS 实现，Kernel 调用）

| 接口 | 谁实现 | Kernel 什么时候用 |
|---|---|---|
| `IMapProvider` | 项目.WCS | 启动时加载 SiteMap + CellMeta + 拓扑，构建 MapSnapshot |
| `IVehicleStateProvider` | 项目.WCS | 派车层次 2②：拿每台车当前 Pose 当 PathPlanner 起点 |
| `IConfigProvider` | 项目.WCS | `IVehicleAdapter.GetDuration` 内部查车型耗时配置 |
| `IGoodsLayer` | 项目.WCS | `CanEnterPose` 判断满载车能否临时占空货位 |
| `ITaskStore` | 项目.WCS | 任务表持久化：Claim 原子更新、状态迁移、幂等保证 |
| `IResourceStore` | 项目.WCS | ResourceLease 持久化：启动对账、重启恢复 |

### 2.3 Kernel 对外暴露的接口（Kernel 定义，项目.WCS 调用）

```csharp
public interface IKernelFacade {
    // 批量派车主入口——WCS 对接 WMS 的核心调用
    Task<DispatchBatchResult> DispatchBatchAsync(
        string siteId,
        IReadOnlyList<DispatchTask> tasks,   // WCS 提供：Goal Pose + 空/载货 + 优先级
        CancellationToken ct);

    // 单车 Route 预览（调试用，不拿租约、不影响状态）
    Task<RoutePreview?> PreviewRouteAsync(int vehicleId, Pose from, Pose to, LoadState load);

    // 看板快照（查询用，只读）
    Task<VehicleSnapshot> GetVehicleSnapshotAsync(int vehicleId);
    Task<SystemSnapshot> GetSystemSnapshotAsync(string siteId);

    // 事件订阅（WCS 关心的结果层面）
    void SubscribeTaskProgress(Action<TaskProgressEvent> handler);  // 任务 Accepted/Executing/Completed/Failed
    void SubscribeAlarm(Action<AlarmEvent> handler);                // CRITICAL/WARNING 告警
    void SubscribeStatusChange(Action<SystemStatusEvent> handler);  // 系统状态变更

    // 人工操作（WCS 管理后台用）
    Task QuarantineCellAsync(string siteId, int cellIdx, string reason);
    Task ReleaseQuarantineAsync(string siteId, int cellIdx);
    Task EvictVehicleAsync(int vehicleId, Pose to);
}
```

---

## 3. WCS 侧需要做的事（按顺序）

### 步骤 1：引用 NuGet + 项目引用

```xml
<!-- WCS 项目 csproj -->
<ItemGroup>
    <PackageReference Include="Scheduling.Contracts" Version="1.0.0" />  <!-- NuGet -->
    <PackageReference Include="Scheduling.Kernel" Version="1.0.0" />     <!-- NuGet -->
    <ProjectReference Include="..\项目.Adapters\项目.Adapters.csproj" />  <!-- 本项目的适配器实现 -->
</ItemGroup>
```

### 步骤 2：DI 注册

```csharp
var services = new ServiceCollection();

// ① Kernel（NuGet，内部自动：实现 ISegmentPermitPort、Orchestrator tick timer、
//    DispatchPolicy + PathPlanner + ResourceLease + DeadlockPolicy；
//    等待 IVehicleCommandPort / IVehicleEventPort / IVehicleAdapter / 6 Provider 注入）
services.AddSchedulingKernel();

// ② WCS 实现 6 个 Provider（每个项目不同）
services.AddSingleton<IMapProvider, SqlSiteMapProvider>();
services.AddSingleton<IVehicleStateProvider, SqlVehicleProvider>();
services.AddSingleton<IConfigProvider, SqlConfigProvider>();
services.AddSingleton<IGoodsLayer, GoodsLayerInMemory>();
services.AddSingleton<ITaskStore, SqlTaskStore>();
services.AddSingleton<IResourceStore, SqlLeaseStore>();
services.AddSingleton<IClock, SystemClock>();
services.AddSingleton<IMetrics, PrometheusMetrics>();

// ③ 项目.Adapters 实现（每个项目不同，追加新设备就加一套）
services.AddSingleton<IVehicleAdapter, FourWayFactoryCAdapter>();
services.AddSingleton<IVehicleCommandPort, FactoryCTcpPort>();
services.AddSingleton<IVehicleEventPort, FactoryCTcpEventPort>();

// 如果后续追加 AGV：
// services.AddSingleton<IVehicleAdapter, AgvFactoryDAdapter>();
// services.AddSingleton<IVehicleCommandPort, FactoryDWifiPort>();
// services.AddSingleton<IVehicleEventPort, FactoryDWifiEventPort>();
```

### 步骤 3：对接 WMS 业务

```csharp
var kernel = sp.GetRequiredService<IKernelFacade>();

// WMS 推任务过来（入库 2 条 + 出库 20 条）
var wmsTasks = await wms.PollNewTasksAsync();

// WCS 自己做坐标换算：WMS XYZ → Kernel Pose
var dispatchTasks = wmsTasks.Select(t => new DispatchTask(
    TaskId: t.TaskCode,
    Goal: coordConverter.ToPose(t.Layer, t.X, t.Y),
    LoadState: t.TaskType == "Inbound" ? LoadState.Empty : LoadState.Loaded,
    Priority: t.IsUrgent ? 99 : 50
)).ToList();

// 一个调用——Kernel 内部自动完成：
//   MapSnapshot 加载 + DistanceMatrix Floyd 构建
//   DispatchPolicy 层次 2① DistanceMatrix 粗筛每台车到每个任务起点 Top-K
//   层次 2② PathPlanner 时空 A* × Top-K 候选车
//   层次 2③ CostMatrix + 匈牙利算法 → 22 任务 × N 台车最优匹配
//   Orchestrator TryAcquireRoute × 成功的 Route
//   下发：IVehicleCommandPort.DispatchRouteAsync → 调到 ③ 里注册的实现
var result = await kernel.DispatchBatchAsync("WH01", dispatchTasks, ct);

// 结果 22 条：
// Success    → VehicleId + RouteId + ETA + 下发成功
// Deferred   → 排队等空车（不是失败，稍后自动重试）
// Rejected   → 硬拒绝（所有车离线、所有提升机故障、场地拓扑断裂...）
```

### 步骤 4：事件回流

```csharp
kernel.SubscribeTaskProgress(e => {
    // e.TaskId, e.RouteId, e.KernelTaskStatus
    switch (e.Status) {
        case KernelTaskStatus.Completed:
            // 入库完成 → 通知 WMS 下架
            // 出库完成 → 通知 WMS 装车
            break;
        case KernelTaskStatus.Failed:
            // 查 FailReason，决定重试 or 人工介入
            break;
    }
});

kernel.SubscribeAlarm(a => {
    switch (a.Level) {
        case AlarmLevel.Critical:
            // 硬件失控、车跑出 Route 范围 → 推送到现场看板
            break;
        case AlarmLevel.Warning:
            // 停滞、Hold 超时、避让降级 → 监控看板统计
            break;
    }
});
```

---

## 4. 6 个 Provider 的最小实现骨架

这是 Kernel 真正需要的数据，WCS 按接口返回即可。接口定义在 `Scheduling.Contracts` 里，具体签名以 NuGet 版本为准。

### IMapProvider

```csharp
// 场地拓扑：格子列表（类型/方向/坐标）、特殊标记、SiteMap 配置
public class SqlSiteMapProvider : IMapProvider {
    public Task<SiteMap> LoadSiteMapAsync(string siteId) {
        // 从 SQL SiteMap 表读：格子类型、Main/Cross 方向、特殊标签（跳轨/换层口/充电位）
        // 构建 SiteMap 不可变对象返回
    }
}
```

### IVehicleStateProvider

```csharp
// 车辆清单 + 当前状态
public class SqlVehicleProvider : IVehicleStateProvider {
    public Task<IReadOnlyList<VehicleState>> GetAllAsync(string siteId) {
        // 从 SQL Vehicle 表读：RmsId、DeviceType、CurrentPose、TimingMultiplier、
        //                       BatteryLevel、IsOnline、HeightProfile、ReverseTravel
        // DeviceType 决定 Kernel 选哪个 IVehicleAdapter 实现
    }
}
```

### IConfigProvider

```csharp
// 车型耗时配置：直行/换向/取放/换层的基础秒数（IVehicleAdapter.GetDuration 内部查）
public class SqlConfigProvider : IConfigProvider {
    public Task<VehicleModelConfig> GetVehicleModelAsync(string modelId) {
        // 比如 FourWay-SXC-4W-V2：
        //   MoveStraight = 1.8s, Turn90 = 3.2s, PickUp = 2.5s, DropOff = 2.5s, ChangeLayer = 12s
    }
}
```

### IGoodsLayer

```csharp
// 独立字典，"这格现在有没有货"，不触发 MapSnapshot 重建
public class GoodsLayerInMemory : IGoodsLayer {
    private Dictionary<int, bool> _hasGoods = new();

    public Task<bool> GetAsync(int cellIdx) =>
        _hasGoods.TryGetValue(cellIdx, out var v) && v;

    // WCS 在取放货完成时更新
    public void SetHasGoods(int cellIdx, bool has) => _hasGoods[cellIdx] = has;
}
```

### ITaskStore + IResourceStore

```csharp
// 任务表：Kernel 用它做 Claim 原子更新、状态迁移、幂等保证
// ResourceLease：Kernel 重启恢复
// 标准 CRUD + 乐观版本号，不多说
```

---

## 5. 完整调用链路（端到端）

```
WMS 推 22 条任务
    │
    ▼
WCS: kernel.DispatchBatchAsync("WH01", tasks)
    │
    ▼
┌──────────────── Kernel 内部自动 ────────────────┐
│ ① IMapProvider.LoadSiteMapAsync → MapSnapshot     │
│    DistanceMatrix Floyd O(N²)                     │
│                                                    │
│ ② IVehicleStateProvider.GetAllAsync → 所有车 Pose │
│    + IConfigProvider 查每台车 DeviceType          │
│    按 DeviceType 选 IVehicleAdapter 实现          │
│                                                    │
│ ③ DispatchPolicy 批量派车：                        │
│    层次 2① DistanceMatrix 粗筛 Top-K              │
│    层次 2② 每候选车跑 PathPlanner（时空 A*）        │
│        · h(n) = DistanceMatrix[node, goal] × 拍数  │
│        · ReservationTable.IsFree（带投影规则）      │
│        · IVehicleAdapter.Expand 返回合法邻居       │
│        · ScarcityWeight 引导 Wait 位置             │
│    层次 2③ CostMatrix + 匈牙利算法 → 最优配对      │
│                                                    │
│ ④ Orchestrator:                                    │
│    对每个选中的 Route:                              │
│      ResourceLease.TryAcquireRoute（整条软预约）    │
│      Commit 或 Rollback（冲突则释放草稿重算）       │
│                                                    │
│ ⑤ 下发：IVehicleCommandPort.DispatchRouteAsync      │
│    （调到项目.Adapters 里注册的实现）               │
└────────────────────────────────────────────────────┘
    │
    ▼
项目.Adapters: FourWayAdapterCommandPort.DispatchRouteAsync(route)
    │
    ├─ 切段（按 10 格/段，适配层自定）
    ├─ 每段下发前：ISegmentPermitPort.RequestPermitAsync(...)  ← Kernel 实现，微秒返回
    │     Grant           → 下发
    │     GrantTruncated  → 截短再发
    │     Hold            → 挂起，等内核事件放行
    └─ 逐段发完
    │
    ▼
四向车硬件
    │
    ▼ 位置上报
项目.Adapters: 硬件报文 → 归一化成 VehiclePositionEvent
    │
    ▼
Kernel: IVehicleEventPort.PositionChanged 事件触发
    │
    ├─ 更新 LastConfirmedCell
    ├─ 释放前一格硬租约
    ├─ 续期当前格硬租约
    ├─ 更新硬租约时间窗
    ├─ 自动重规划（如果硬租约超出 Route.Reservations.ToTick）
    ├─ 死锁检测（WaitForGraph 环）→ Victim 解除
    └─ 停滞检测（超时 + 缓冲还没 Confirmed）→ Suspect + 告警
    │
    ▼
Kernel: kernel.SubscribeTaskProgress 回调 → WCS → WMS
```

---

## 6. 追加新设备：只需要做三件事

场景：项目从 2 台四向车扩展到 **2 台四向车 + 3 台 AGV（走 WIFI 协议）**。

| # | 做什么 | 在哪做 | Kernel/Contracts 改不改 |
|---|---|---|---|
| 1 | 写一套新实现：`AgvAdapter : IVehicleAdapter`、`AgvWifiPort : IVehicleCommandPort`、`AgvWifiEventPort : IVehicleEventPort` | 项目.Adapters | ❌ 一行不改 |
| 2 | DI 注册新实现（见 §2 步骤 2） | 项目.WCS | ❌ |
| 3 | Vehicle 表里加新车行，DeviceType = "AGV-FactoryD"；Config 表里补 AGV 车型耗时 | 项目数据 | ❌ |

**核心验证**：追加完新车后，KernelFacade.GetVehicleSnapshotAsync 应该能看到 5 台车，DispatchBatchAsync 应该能自动把 AGV 纳入派车候选池（DistanceMatrix 粗筛 + PathPlanner 用 AgvAdapter 的 Expand）。

---

## 7. WCS 不应该做的事（红线）

| ❌ 不要做 | 为什么 |
|---|---|
| 自己算路、自己算时间窗、自己判断冲突 | Kernel 的单一真源被绕过 → 两份数据不一致 → 现场撞车 |
| 解析硬件报文、自己实现心跳超时判定 | 协议知识归适配层，换设备就得改 WCS |
| 写死车型耗时、写死场地尺寸、写死避让半径 | IVehicleAdapter + SiteMap 配置就是干这个的 |
| 绕过 Kernel 直接改 ResourceLease / 改 Route.Reservations | Kernel 内部状态会崩 |
| 自己维护一份"这格有没有车"的状态字典 | IVehicleStateStore + ResourceLease 已经是真源，多一份就是多一份 bug |

---

## 8. 最小集成检查表

把以下 checklist 勾完，就能跑通第一批任务：

- [ ] Scheduling.Contracts + Scheduling.Kernel NuGet 引用
- [ ] DI 注册 Kernel（services.AddSchedulingKernel()）
- [ ] DI 注册 6 个 Provider（IMapProvider / IVehicleStateProvider / IConfigProvider / IGoodsLayer / ITaskStore / IResourceStore）
- [ ] DI 注册至少一套 IVehicleAdapter + IVehicleCommandPort + IVehicleEventPort 实现
- [ ] IMapProvider 能返回 SiteMap（格子拓扑 + 特殊标记 + SiteMap 配置）
- [ ] IVehicleStateProvider 能返回所有车的当前 Pose + DeviceType + TimingMultiplier
- [ ] IConfigProvider 能返回 DeviceType 对应的车型耗时配置
- [ ] KernelFacade.DispatchBatchAsync 能被调用
- [ ] KernelFacade.SubscribeTaskProgress 能收到任务状态变化
- [ ] IVehicleCommandPort.DispatchRouteAsync 真的能把 Route 发到硬件
- [ ] IVehicleEventPort.PositionChanged 真的能从硬件收到位置事件
- [ ] 跑一批 3~5 条入库任务，看车是不是按 Route.Reservations 的时间窗互不冲突地跑完
