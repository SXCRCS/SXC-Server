# TCP 车辆链路补齐方案（v3，已实施，未提交）

> 实施进度（2026-12-10）：按用户 v3 决定（本版也做层均衡，除用户反对项外全部实施）已完成 T1–T7、C1–C4、§5 驱动编码、§6 任务开始回告、§7 L1–L6，另补派车试算跨层估算。T7 持久化会话绑定：存储改为每次启动经 BindSession 取本会话实例（写权令牌、地图、拍号换算、作业缓存各自独立，旧会话迟到的写按旧令牌被围栏拒绝），KernelHost 启停闸让启动与停止串行、并发启动只有一个会取写权。全解决方案编译 0 错误，kernel-regression 15/15 PASS；回归不经过网关 / 执行器 / 驱动 / 提升机适配器，这些部分须联调验证。未做：§6 故障写设备状态与归档、充电结束 task_kind 98（待用户定）；设备任务台账与本会话内核存储共用写权令牌，旧会话迟到的设备任务写同样被拒，执行器随即放弃补写、不再发新任务（须联调验证）。现场配置要求与详细记录见 HANDOFF_TODO.md。

状态：草案 v2（2026-12-10）。本文只改文档，未改代码；§10 的待决事项确认后再实施。

v2 按用户答复修订的内容：
- Galaxis 车不支持 taskType 9 急停；
- 驱动 EncodeOutput 要补，且按原有 Device 结构写；
- 内核派车时，任务完成和货位解锁归内核负责；
- 本版要做多层换层；
- 监听地址配置不在本方案范围内；
- 提升机仍走 OPC UA（"OPC 本项目不用"只指 PLC 四向车）。

范围：只针对 TCP（Galaxis 协议）四向车，由内核派车。PLC/OPC UA 四向车的代码原样保留、不改，本项目不使用。提升机仍走 OPC UA（用户 2026-12-10 确认）：西门子 PLC 经 OPC UA 服务器访问，复用现有的 `SiemensPlcConnection` 和 `ElevatorStandardDriver`，只复用、不改动。

与旧方案的关系：本文替代《车辆统一观测、内存推送与执行优化方案》中与 TCP 车和内核派车相关的部分。旧方案的共享观测迁移（§4、§5、附录 A/B）本版不做；旧方案 §8.1 的执行器 P1 结论原样沿用（见 T7）。

## 1. 结论

### 1.1 车辆状态的内存归属：同一入口、单向推送，内核内只有一份

每帧都在同一个每车串行的消费循环里处理，只解码一次，然后分两路：

```
TCP 收帧 → 驱动 DecodeInput（只解一次）
   ├─ Refresh → CGetInfo（MDevice）                  监控、旧界面使用的展示副本
   └─ PostStatus → 车邮箱 → VehicleExecutor           内核里这辆车的唯一写者
                        └─ 事件 → SiteRuntime（位置、占用、生命周期）
                                └─ ProjectionWriter → rms_vehicles / WCS_CELL 锁（仅 Active）
```

- **内核里每辆车只有一份状态**：VehicleExecutor 是唯一写者，SiteRuntime 只吃它发出的事件。派车判断只看这一份，这就是内核的统一内存。
- **CGetInfo 是旁路副本**：给监控和旧界面用，不参与派车，内核也不读它。两份数据出自同一帧、同一次解码、同一个串行循环，所以不会乱序。不过两边的换算口径不同，比如 carStatus 4，内核按 Manual 处理，旧口径不是。
- **不再做共享观测迁移**，`VehicleRuntimeStore` 保持现状，留给 PLC 遗留代码。
- **不设数据 TTL**：车约 0.5 秒报一帧，不存在"数据陈旧"的问题。只保留"帧停了"的离线判定，由内核 `OfflineMs`（默认 3000ms）负责。

### 1.2 缺口分布

| 类 | 内容 | 章节 |
|---|---|---|
| 下行执行可靠性（P1） | 停车、作废、重发、超时 | §3 |
| 连接层健壮性（P2） | 监听失败不重试；半开连接没有事件 | §4 |
| 驱动编码 | Galaxis 驱动的 EncodeOutput 未实现 | §5 |
| 内核业务缺口 | 任务开始回告、故障落库、满电结束充电 | §6 |
| 多层换层 | 提升机端口没有实现，契约粒度不够 | §7 |

## 2. 现状链路（2026-12-10 核对）

| 环节 | 位置 | 状态 |
|---|---|---|
| 监听、分帧、seq、每车队列 | `Infrastructure.Connection/GalaxisTcpConnection.cs` | 完整。RCS 作服务端，每车一个有界队列（100）和一个串行消费循环 |
| 解码、心跳应答 | `Drivers/FourWayVehicleGalaxisDriver.DecodeInput`；`AutoConnectTcpCommandHandler.cs:94-107` | 完整。上行只有 51 字节状态帧；命令帧和应答帧为 25 字节（`GalaxisCodec.cs:25,27`） |
| 刷新、推内核 | `AutoConnectTcp:150-188`；`AutoReceiveTcp:50,72-98` | 完整 |
| 断线 | 断开 → null 帧 → PostOffline | 有。半开连接没有事件（C2） |
| 车辆登记 | `GalaxisVehicleLinkProvider` → StartKernel AddVehicle，另有自动登记 | 完整。运行中新增设备需要重启 |
| 下行 | Gateway → Executor → GalaxisVehicleCodec 编码 → 落库 → Link → Write | 能走通，但不经过驱动（§5），可靠性见 §3 |
| 任务完成、货位 | BusinessBridge → BusinessTaskService/Repository；ProjectionWriter | 大部分已覆盖（§6） |
| 换层 | `ILiftPort` 没有实现，StartKernel 传 `lift: null` | 含换层段的路线必定失败（§7） |

## 3. P1：下行执行可靠性（内核切 Active 前必须修）

**T1. 停车期间仍会重发原运动命令。**
- 现状：`VehicleExecutor.OnTickAsync:343` 只判断 `Status == Sent`，不看 `_stopping`。
- 改：重发条件加上 `_stopping == null`。

**T2. 离线时的重发也计次。**
- 现状：`SendFrameAsync`* 吞掉发送异常；车离线时连发 3 次就判 Unknown，分不清"没发出去"和"车没回"。
- 改：重发前判断 `_online`，离线时不发、不计次，上线后计数从 0 开始。与 T1 合成同一个运动命令重发门控。

**T3. 作废"确认"是假的。**
- 现状：`FourWayModelAdapter.cs:78` 没有声明 `AsyncInvalidateAck`，所以人工登记时 `SiteRuntime.VehicleState.cs:245` 一调用就提交，车可能还在走。内核和 Executor 的异步确认路径都已写好（`SiteRuntime.VehicleState.cs:238-257`；`VehicleExecutor.cs:140-150`、`384-407`），只差这个能力位。
- 改：`Devices` 加上 `AsyncInvalidateAck`。必须与 T4、T5 同批上线。

**T4. 停稳超时仍然报"作废成功"。**
- 现状：`:360-362` 超时后进入 `FinishStopAsync`，任务被存为 Cancelled，`_task` 被清空；随后 `AdvanceAsync:384` 发出 `VehicleCommandsInvalidated(..., true)`。
- 改：
  - 停稳超时时，作废发 `false`；
  - 活动任务存为 Unknown，保留占用，交人工处理；
  - 内核收到 `false` 后，走已有的"登记被拒"出口。

**T5. 不支持急停：作废和取消只能等车走完当前段（用户确认）。**
- 现状：适配器的能力位和注释写的是"不支持急停"，内核的取消也已降级为"走完当前段"（`SiteRuntime.cs:1096`）；但作废路径仍然发 taskType 9 急停帧（`VehicleExecutor.cs:132`、`148` → `651-659`）。
- 改：
  1. Executor 发急停帧之前，先看车型是否声明了 `InstantStop`；没声明就不发，只等车走完本段、停稳。这条判断按能力位写，不在执行器里写协议特例。
  2. 车走完本段并报 Success 时：现在 `FinishStopAsync` 一律把任务存为 Cancelled。改为停稳格等于本段终点、且车报了 Success 时存 Completed，让台账与实际一致。
  3. 车在乘梯途中收到作废：乘梯过程不能中断，等 RideAsync 结束后再进入停车流程。
  4. `StopEvidenceTimeoutMs`（执行器）和 `InvalidateAckTimeoutTicks`（内核）都要大于最长单段的执行时间（含乘梯），具体值由现场给出。

**T6. 回执之后没有"无进展"超时。**
- 现状：任务转为 Accepted 后，`OnTickAsync` 不再检查它（`:343`）。车如果不动也不报完成，路线会永久挂起，而且不报警。
- 改：Accepted 状态下，连续 N 秒位置不变、车也不处于 Busy，就报 `Fault("NoProgress")`，任务存为 Unknown。N 放进 `VehicleGatewayOptions`。

**T7. 旧方案已核实的执行器 P1（沿用 2026-12-09 结论，详见旧方案 §8.1）：**
- Gateway.Post 静默拒投；DisposeAsync 吞掉超时，等待者没有收尾。
- PersistentKernelStore、PersistentDeviceTaskStore 共享可变的会话绑定。
- SaveTaskAsync 吞异常，终态写失败没有补写义务。
- TrySaveNewAsync 失败后换新 TaskId；Unknown 没有收敛出口。

## 4. P2：连接层与执行器健壮性

- **C1 监听失败不重试。**
  - 现状：`GalaxisTcpBackground.cs:24-40` 只调一次；`OpenServer` 失败后只记日志（`Infrastructure…GalaxisTcpConnection.cs:310-333`*）。
  - 改：在 `Infrastructure.Connection/GalaxisTcpConnection` 内部按间隔重试，`Close` 时停止。
- **C2 半开连接没有断开事件。**
  - 现状：车断电或拔线后，监控会一直显示在线。
  - 改：在每车消费循环（`Consume`，`:425`*）里加静默超时：超过 OfflineMs 没收到帧，就投一个 null 帧走现有的离线路径，但不关闭 socket。
- **C3 旧方案 P2 沿用。** AddVehicle 的登记窗口与 TickAll 存在竞态（运行中自动登记会触发）；Raise 对多播委托只 catch 一次；MailboxWarnDepth 漏拷参数。
- **C4（可选）seq 回退误丢帧。** `AcceptSeq`（`:551`*）在差值 ≥128 时判为回退并丢弃。改：连续 N 帧都判为回退时，重置 seq 基准。

## 5. 驱动编码：按原有 Device 结构补齐 EncodeOutput

**原有结构（模式 B）**，见 `RmsInstructionsScheduleCommandHandler.cs:4540-4665`*，分三步：
1. 业务层准备消息 DTO（`SendRCSTaskMessage`：任务号、命令类型、起终点 Bay/Row/Tier）；
2. `Factory.CreateDriverInstance(设备.Driver)` 创建驱动，调用 `driver.EncodeOutput(车号, 消息)` 得到 byte[]；
3. 按 `Parameter["connection"]` 取连接，执行 `Write`。

驱动只负责组帧，不碰业务，也不碰地图。

**Galaxis 按同一结构对应：**

| 原结构 | Galaxis 实现 |
|---|---|
| 业务层准备消息 | `GalaxisVehicleCodec`：把 `VehicleCommand` 经地图换算成 `GalaxisCodec.Command`。现有换算代码原样拆出来，算法不改 |
| 驱动组帧 | `FourWayVehicleGalaxisDriver.EncodeOutput(int, object)`：收到 `GalaxisCodec.Command`，调用 `GalaxisCodec.EncodeCommand`，产出 25 字节帧 |
| 工厂按设备配置创建驱动 | `GalaxisVehicleCodec` 持有按 `WCS_DEVICE.Driver` 用 `Factory.CreateDriverInstance` 创建的驱动，写法与上行的 `AutoConnectTcp:48` 一致 |
| 连接 Write | 不变：`GalaxisVehicleLink` → `GalaxisTcpConnection.Write` |

要点：
- **消息类型**：直接用现有的 `GalaxisCodec.Command`，不新增 DTO，也不改 `SendRCSTaskMessage`（PLC 还在用）。
- **堵住旧协议回退**：三参重载 `EncodeOutput(Device, Instruction, header)` 在 Galaxis 驱动里覆写成明确抛 `NotSupportedException`（提示"Galaxis 车由内核下发"），不再落到基类的 20 字节旧协议。旧的手动 Reset、Clear、Acknowledge 入口对 TCP 车会因此得到明确报错，现在则是被 CRC 校验静默拒收。
- **同步／异步**：`IVehicleCodec.Encode` 是同步契约，驱动的 `EncodeOutput` 返回 `Task<byte[]>`，但实际是同步完成的。保持内核契约不变，在 Codec 里同步取结果即可。备选是把 Encode 改成异步，那要改 Kernel 契约和 Executor 的 4 处调用（`:197、538、655、720`），不建议。
- **顺序不变**：仍是先编码、再落库、再发送，落库保存的就是驱动产出的帧，重发也用这一帧。
- **心跳应答有两份实现且不一致**：驱动回带 deviceType（`Driver:124`），`GalaxisCodec.EncodeHeartbeatAck` 填 0（D-5）。生产环境用的是驱动这一份。建议驱动改为调用 GalaxisCodec 的同一实现；取值以哪个为准，联调时确认（Q6）。
- **可选整理**：`DecodeInput` 也改为调用 `GalaxisCodec.DecodeStatus` 再转成 Data，让协议布局只保留一份。20000 帧一致性验证已证明两者等价，这属于不改行为的整理，排在最后做。

## 6. 任务完成与货位解锁：归内核负责

**结论**：内核派车的车，任务、货位、车表只能有一个写者，那就是内核。旧事件不接；如果接上，会和内核在 `WCS_CELL.run_status_rms`、`rms_vehicles`、`rms_tasks` 上双写，并且重复回告 WMS。`AutoReceiveTcp:63` 的注释改为写明这条决定。

**内核已覆盖的部分**（子代理核对*）：

| 旧副作用 | 内核实现 |
|---|---|
| 货位解锁 | ProjectionWriter 按车的占用格先清后锁（`KernelProjectionRepository.cs:100-181`），**仅 Active 时写** |
| 取货后起点无货、放货后终点有货及条码 | `BusinessTaskRepository.cs:110、128-129` |
| 任务完成回告 | WMS `VehicleComplete`、WCS `UpdateVehicle`（`BusinessTaskService.cs:49-68`） |
| rms_tasks 状态和删除 | `BusinessTaskRepository.cs:77-91、136-160` |
| rms_vehicles | ProjectionWriter 写 8 列 |

**需要在内核补的缺口**：沿现有链路 BusinessBridge → IBusinessTaskPort → BusinessTaskService/Repository 补，不接旧事件。

| 缺口 | 旧实现 | 说明 |
|---|---|---|
| 任务开始回告 WMS（VehicleExecute）、rms_tasks 开始时间 | `AutoReceiveFourEventHandler_Status.cs:280-284` | 内核未见 |
| 车故障写设备状态、故障归档 | `…_UpdateRmsVhicle.cs`（UpdateDeviceState、ArchiveError） | 待核实内核是否已有等价实现 |
| 满电结束充电 | `…_ChargeEnd.cs`（建 task_kind 98） | 对照表"充电 ⚠️"；充电开始和结束由谁下发待定（Q5） |
| 提升机出口解锁 | `…_UpdateCellLocked.cs:141-181` | 并入 §7 |

前提：ProjectionWriter 只在 Active 模式下写车表和货位锁，Shadow 模式下没人写。TCP 车要切到 Active，功能才完整。

## 7. 多层换层（本版要做）

### 7.1 现状

| 方面 | 现状 |
|---|---|
| 契约 | 只有 `ILiftPort.RideAsync(rmsId, liftId, fromCell, toCell, ct)`（`VehicleContracts.cs:73-75`），没有任何实现；StartKernel 传 `lift: null` |
| 执行流程 | 进梯是普通 Move 段，不等提升机任何信号。换层段调用 RideAsync，没有超时，也没传取消令牌（`VehicleExecutor.cs:594`）；成功后发"设置坐标"（taskType 7），停稳即完成（`:582-606`）。`_liftRiding` 只存在内存里，重启对账不认识乘梯中的任务 |
| 规划 | 提升机格会产生 ChangeLayer 邻居；提升机是独占设施资源（Permit 判据④），车的占用离开成员格才释放；载货车不能乘梯 |
| 调度 | `AllowChangeLayer` 默认 false，跨层作业和跨层充电都被过滤；层均衡（LayerRebalance）没有产出方；旧的 AutoChangeLayerTaskJob 在 Active 下被门控跳过（`LegacyJobGate.cs:17`） |
| 配置 | `Kernel:Map:Lifts` 配了 3 台占位提升机（Id 1~3），与 WCS_DEVICE 里的提升机设备号没有映射 |
| 旧程序 | 提升机：DeviceType.Elevator，`ElevatorStandardDriver` + `SiemensPlcConnection`（OPC UA），10 字节指令，ElevatorPickup(1502)/ElevatorSend(1503)。门控：进车要求字节8 bit0=0、bit1=1、bit2=1；出车要求 bit1=1、bit3=1；车出梯后写 Flag6；同一台梯串行 |

### 7.2 缺口与改法

- **L1 契约粒度不够。**
  - 现状：旧流程在车进梯前要等"层到位、梯空、允许进车"，车出梯后要写"出车完成"；内核只有"乘梯"这一步。
  - 改：在现有接口 `ILiftPort`（`VehicleContracts.cs`）里补两个方法：
    - 进梯许可：叫梯到车所在层，等进车门控满足；
    - 出梯完成：写 Flag6。

    RideAsync 的语义收窄为：车已在梯内，梯把车送到目标层，并满足出车门控。

    Executor 侧：发终点为提升机格的 Move 段之前，先取进梯许可（异步，结果投回邮箱，与 RideAsync 同一写法）；车停稳在提升机格之外后，调用"出梯完成"。
- **L2 超时、取消与重启。**
  - 进梯许可和乘梯都要有超时，参数放进 `VehicleGatewayOptions`，调用时传入取消令牌。
  - 重启对账要能识别"乘梯中"的设备任务：按提升机状态和车报的层号判断是否已到层，判断不了就标 Unknown，交人工处理。
- **L3 提升机适配器实现。**
  - 照 `GalaxisVehicleLinkProvider` 的写法：Kernel 侧加一个提升机端口提供者接口（与 `IVehicleLinkProvider` 同样的形式），Device 侧实现，在 `Device/DependencyInjection.cs` 注册；`StartKernel:126` 改为从提供者获取。
  - 实现内部复用 `ElevatorStandardDriver` 和 WCS_DEVICE 里配置的连接，不重写提升机通讯；提升机状态的读取复用旧程序现有的提升机接收路径（实施前核对）。
- **L4 编号映射。** `LiftOptions`（`SiteMapModels.cs:62-83`）加一个 WCS_DEVICE 设备号字段；各层的 coord、conveyor 参数仍取自 WCS_DEVICE。
- **L5 调度开关。** `AllowChangeLayer` 接到 Kernel 配置（`StrategyConfig.Layer`）。
- **L6 主动换层（层均衡）。** 对应旧的 AutoChangeLayerTask，内核里目前没有产出方。本版做不做待定（Q2）。
- **L7 与旧程序并行。** 确认 Active 模式下，不会有旧代码再给同一台梯发指令、写同一个 PLC 点位。旧 AutoChangeLayerTaskJob 已被门控；手动换层入口按对照表 `:50` 转 Move，待联调确认。

新文件：L3 的 Device 侧实现按现有结构需要新文件，例如 `Device/Connections` 下的提升机端口和它的提供者。按"沿用既有框架"的规则，放置位置先请用户确认（Q3）。L1、L2、L4、L5 都只改现有文件。

## 8. 改动放置

| 项 | 文件 |
|---|---|
| T1–T6、L1 的 Executor 部分、L2 | `RCS.Domain.Kernel/Vehicles/VehicleExecutor.cs` |
| T3、T5 能力位 | `RCS.Domain.Device/Vehicles/FourWay/FourWayModelAdapter.cs` |
| T6、L2 参数；C3 参数拷贝 | `Kernel/Vehicles/VehicleContracts.cs`（`VehicleGatewayOptions`）、`StartKernelCommandHandler.cs`、appsettings 现有内核配置节 |
| T7 | `TcpVehicleGateway.cs`；`Infrastructure.Repository/Kernel/Persistence/` 下现有的 Store |
| C1、C2、C4 | `RCS.Infrastructure.Connection/GalaxisTcpConnection.cs` |
| F1（§5） | `Device/Drivers/FourWayVehicleGalaxisDriver.cs`、`Device/Vehicles/Galaxis/GalaxisVehicleCodec.cs`、`GalaxisFourWayModelProvider.cs` |
| §6 | `Kernel/Legacy/BusinessBridge.cs`、`IBusinessTaskPort` 所在文件、`Infrastructure.Repository/Kernel/` 下的 BusinessTaskService 与 Repository；`AutoReceiveTcpCommandHandler.cs` 只改注释 |
| L1 契约、L3 提供者接口 | `Kernel/Vehicles/VehicleContracts.cs`、`VehicleLinkProvider.cs` |
| L3 实现 | Device 侧新文件，待 Q3 确认 |
| L4、L5 | `Kernel/Models/SiteMapModels.cs`、策略配置所在文件、appsettings |

约束：
- 除 L3 外，不新增 .cs 文件；
- 不加功能开关；
- 依赖方向保持 Device → Kernel；
- PLC/OPC UA 车辆代码和 `VehicleRuntimeStore` 不改。提升机只复用现有连接和驱动，不改动它们。

## 9. 实施顺序

1. T1 + T2：发送门控。
2. T3 + T4 + T5：作废闭环，按"不急停"口径，同批上线。
3. T6：无进展超时。
4. T7：逐项修复。
5. §5：驱动编码。
6. §6：内核业务缺口。
7. §7 多层换层：先核对旧提升机经 OPC UA 的接收路径和现场信息（Q4），再做 L1–L5，然后联调；L6 按 Q2 的结论决定。
8. C1–C4：连接层与执行器健壮性。
9. 旧方案 §6 的机械整理（Executor 拆 partial、Gateway 改名）。

每一步都要求编译 0 错误，现有 kernel-regression 场景全部通过（HANDOFF_TODO 当前记为 15 个）。

协调：HANDOFF_TODO 顶部的"SiteRuntime 彻底解环拆分"正在改 `RCS.Domain.Kernel` 的 Runtime、Vehicles 等目录。本方案涉及 VehicleExecutor、SiteRuntime 的改动，须等拆分完成后再动，或与之协调，避免两边同时改同一批文件。

## 10. 验收与待决

**新增回归场景：**
- 停车期间不重发原运动命令；
- 离线时不计重发次数，上线后补发；
- 作废要等车走完当前段、停稳后才确认；停稳超时报作废失败，且占用保留；
- Accepted 后无进展会报故障；
- 驱动产出的命令帧与原 Codec 产出的逐字节一致；
- 提升机：进梯门控不满足就不进梯；乘梯超时报故障，且不释放占用；出梯后写出车完成；重启时乘梯中的任务进入对账；载货车不会规划出换层段。
- 回归工程（`outputs/phase4-validation/KernelRegression`）里是否有模拟提升机，尚未核实；没有的话需要补一个。

**联调：** 上线、位置、停稳、任务回执、断线离线、作废、换层全流程。

**待决事项：**
- **Q1 提升机通讯方式**：已确认（2026-12-10），提升机仍走 OPC UA，与 `ILiftPort` 注释一致；"OPC 本项目不用"只指 PLC 四向车。
- **Q2 换层范围。** 只做"作业跨层时经提升机换层"，还是也要旧版的主动层均衡？
- **Q3 新文件放置。** L3 提升机端口的实现放在 Device 的哪个目录、用什么文件名？
- **Q4 现场信息。** 提升机设备号、各层 coord 与内核格号的对应关系、实际耗时、bit 定义是否与旧版一致。
- **Q5 充电。** 充电的开始和结束由谁下发？
- **Q6 心跳应答。** deviceType 应回带原值，还是填 0？

## 11. 不做

- 不做共享观测迁移，不新增 `VehicleObservation`，不改 `VehicleRuntimeStore`；
- 不改 PLC/OPC UA 车辆代码；
- 不接旧的 AutoReceiveFourEvent 业务事件；
- 不改连接归属，不改协议格式，不加功能开关。

---

行号均为 2026-12-10 读取时的位置。标 * 的由子代理只读核对，主会话未逐行复核；其余由主会话直接读源码确认。本文未执行编译、回归或联调。
