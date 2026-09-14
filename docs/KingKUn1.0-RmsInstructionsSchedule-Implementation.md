# KingKUn 1.0 — RmsInstructionsSchedule / AutoReceiveFour 改造说明

## Step8 / Step8.1 订阅升级（车态内存 + 占格升序）

### 目标

1. **车态热数据进内存**：Receive 解码后 `VehicleRuntimeStore.Publish`，调度门控只读 TTL 内快照。
2. **统一占格锁序**：Receive 解锁 / Schedule 加锁经 `CellLeaseService`，`cell_code` **升序** 写 `WCS_CELL`。
3. **原逻辑可回退**：开关关闭后走 else / 注释旧循环。

### Step8.1 复查增补（相对 Step8）

| 问题 | 修复 |
|------|------|
| Receive/Schedule 共用一个 `UseSortedCellLease` 互相覆盖 | 拆成 `UseSortedUnlock` / `UseSortedLock` |
| 门控用了 Runtime，后续仍读 `devinfo.MotionStatus` | 本拍统一 `motionStatus` |
| 解锁与写车同 Index=40，扇出顺序不定 | Unlock=`20` → Vehicle=`30` → Status/Charge=`40` |
| Status/ChargeEnd Trigger 再次进解锁/写车 Handler | Handler 开头过滤非空 `EventName` |
| 朝向只用 CGetInfo | Snapshot 增加 `TowardX`，Send 优先热态 |
| 陈旧日志每拍刷屏 | `StaleLogCoolingSeconds` 冷却 |
| 当前格 guid 空直接失败 | Lock 对当前格 soft-fail |

### 新增类型

| 类型 | 生命周期 | 职责 |
|------|----------|------|
| `VehicleRuntimeStore` / `VehicleRuntimeSnapshot` | Singleton | Receive 单写；`ResolveMotionStatus` / `TryGetFresh` |
| `CellLeaseService` | Scoped | `UnlockCellsSortedAsync` / `LockCellsSortedAsync` |

### 开关

**AutoReceiveFourCommandHandler**

| 开关 | 默认 | 含义 |
|------|------|------|
| `UseVehicleRuntimeStore` | true | Publish 热快照 |
| `UseCellLeaseUnlock` | true | → `CellLeaseService.UseSortedUnlock` |
| `EnableReceiveScaffoldLog` | true | `[RMS-RECV][KingKUn1.0][Step8.1]` |

**RmsInstructionsScheduleCommandHandler**

| 开关 | 默认 | 含义 |
|------|------|------|
| `UseVehicleRuntimeStore` | true | 运动/朝向门控读 RuntimeStore |
| `UseCellLeaseLock` | true | → `CellLeaseService.UseSortedLock` |

### Event 顺序（同一默认 Trigger）

```text
Index 20  UpdateCellLocked   → 升序解锁 C
Index 30  UpdateRmsVhicle    → 限频镜像 V
Index 40  Status/ChargeEnd   → 仅 EventName 匹配时执行
```

### 数据流

```text
PLC 帧
 → 解码 → CGetInfo + VehicleRuntimeStore.Publish(含 TowardX)
 → Trigger(默认, EventName=null)
      → UnlockSorted → 镜像写车表
 →（条件）Trigger Status / ChargeEnd（Unlock/Vehicle 因 EventName 跳过）

Schedule
 → Claim 1
 → motionStatus = ResolveMotionStatus
 → … 决策（蠕动/清锁同用 motionStatus）…
 → LockSorted → 写 I 已发送
```

### 回退

1. 订阅：`UseVehicleRuntimeStore=false`、`UseCellLeaseUnlock=false`
2. 调度：`UseVehicleRuntimeStore=false`、`UseCellLeaseLock=false`

### 后续（仍可做）

- `UpdateRunStatusRmsKun` / `ExceptWillLocked` 批量清锁也收口到升序单点或同服务
- AutoFinish 路径解锁走 CellLease
- 多实例占格 CAS
- Event 按设备有序队列（彻底串行化扇出）
