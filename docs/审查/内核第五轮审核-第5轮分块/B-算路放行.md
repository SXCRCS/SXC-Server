# B 算路和放行 审核结果（只读代码，没有编译、没有跑测试、没有复现）

共 4 条：高 1、中 3。待确认 4 条。

结论先说：正常登记、在线的车之间，放行这一关没找到能让两台车进同一格、在通道里挨着或迎面的入口。换路、续程、让位、充电、人工移车、重启后重算，全部走同一个 `PermitService.CheckStep`，没有旁路。下面 4 条都出在“车不在这套账里”“停在哪”“账放不掉”“叫谁让”上。

---

## B-01【高】配置里有、还没登记进内核的车，算路和放行都看不见，别的车会朝它开过去

- 位置
  - `RCS.Domain.Kernel/Services/KernelSessionFactory.cs:277-300`（`HookAutoRegister`：收到第一条有格码的位置才登记）
  - 同文件 `:103-104`（换图后车位置、占用、隔离全清，等车上报再登记）
  - `Runtime/RecoveryService.cs:154-165`（只看已登记的车有没有结论；一台都没有时马上转运行）
  - `Runtime/PlanningView.cs:69`、`Runtime/PermitService.cs:88`（只遍历 `_vehicles`）
  - `CommandHandlers/KernelManualCommandHandler.cs` `ExecuteAsync` 开头（车没登记就拒绝，回“未在内核登记”）
- 触发步骤
  1. 换了地图（格号变了）重启，或第一次启用，或新加了车。`vehicle_runtime` 里没有这些车。
  2. 车 B 这时关机、断线，或停的地方扫不到码，但人和设备都在轨道或通道里。
  3. 车 A 开着，报了位置，自动登记，转空闲。
  4. 派车给 A 派单。算路、放行里没有 B，路线直接穿过 B 停的格，逐格放行。
- 后果：A 撞 B。人想提前登记 B 的位置也不行，会被拒绝，只能靠记得去隔离那一格；换图时连以前的隔离格也清了。启动日志只说“车位置清掉了”，不说哪几台还没登记。
  B 后来上电，登记时不查那一格是不是已经放行给别人（`SiteRuntime.RegisterVehicle` `:227-240`），两车占用相交，`CheckInvariants` 让全场停放行。
- 源头：内核把“不知道车在哪”当成“没有这台车”。库里有记录的车没上报时会照旧占格，没有记录的车没有任何保护。
- 已反查
  - `KernelSession.WaitForRegistration`（`:108-130`）正好是“车都登记完再派车”，但只有模拟重置调用（`SimulationResetService.cs:61`），生产启动不调用。
  - 派车、`LayerCapacity`、投影都只看内核里已登记的车，没有别处挡住。
  - `docs/审查/` 里查过：只有“未登记的车不算每层名额”，没报过这一条。
- 改法（要用户定口径）
  1. 配置里启用的四向车有没登记的，先不派新单，页面提示是哪几台、为什么。沿用现成的 `WaitForRegistration`，不用新写一套。
  2. 允许人对“配置里有、内核没登记”的车登记位置，或把它停用；处理完就恢复派车。
  - 不按时间放开。

---

## B-02【中】取消时车会正好停在层间线口对着的那格（或别的拐角禁停格）

- 位置
  - `Vehicles/VehicleExecutor.cs:598-604`（`FinishCancelIfStopped`：手上这条指令一做完就结束，不看这一格能不能停）
  - `Adapters/DeviceTaskSplitter.cs:27-34`（指令在拐角处截断，不管拐角是不是禁停格）
  - `Runtime/SiteRuntime.RequestLife.cs:107-111`（`RunHeldCancelsAsync`）、`Runtime/LiftZone.cs:17,23`（`Inside`、`CancelWaits`）
- 触发步骤（换层或站台出来的车，最容易碰到）
  1. 车在层间线或轿厢里，人点取消。内核先记下，“等它开出来后自动取消”。
  2. 车开出来，要在口对着的那格拐弯。第一条指令的终点就是这一格。
  3. 车扫到这一格，内核确认位置。这时已放行还没走完的格里没有层间线了，`CancelWaits` 变成 false。
  4. 车要连续 2 帧停稳才算做完这条指令，内核每秒看一次，取消多半在这中间发到。
  5. 执行器做完这条指令，看到在取消，直接结束路线，车停在口对着的格上。放行其实已经给到了后面能停的格。
  - 在主轨道上正常走、要在这一格拐弯的车，被取消时也一样。字典里配的禁停格在拐角上的也一样。
- 后果：违反“层间线口对着的轨道不能停车”。里面的车出不来，外面的车进不去。
  空车一般几秒到十几秒后会被“离开轨道”叫走，自己会好。没有别的停点、电量太低不能动，或人取消的是载货车的路线时，就一直停在口上，要人处理。
- 源头：放行按“只在能停的格结束”给，执行器取消时按“指令边界”停，两边口径不一样。
- 已反查
  - 放行侧 `IsLegalStop` 已把口格算禁停，正常走不会停在这里；避让选点、人工移车的目标也已拦。只有取消这条路没拦。
  - 空闲让位 `YieldIdleBlockersAsync`（`DispatchCoordinator.Yield.cs:111-114`）是事后补救，选不出停点就不动。
  - `内核全流程评审.md:1203` 写了“取消：走完手上这一条指令再停，停在哪格收哪格”，那是在 2026-12-26 定“口对着的格不停车”之前写的，没讲这个例外。A04-1 报的是人工移车目标选口格（已改），不是这一条。
- 改法：只改 `VehicleExecutor` 一处。取消时如果停的这一步不是合法停点、已放行的后面还有合法停点，就接着走到最近的那个合法停点再结束。放行的末端一定是合法停点，所以总能找到。不用问新许可，占用也不会变多。

---

## B-03【中】断电、离线的车身上带着路线时，人工登记不了位置，它占的格一直放不掉

- 位置
  - `Runtime/VehicleLifecycle.cs:207-233`（有路线就要先等执行器确认“命令已作废”，等 `InvalidateAckTimeoutTicks` = 20 拍）
  - `Vehicles/VehicleExecutor.cs:572-576`（车不在线就不发确认）
  - `Vehicles/VehicleExecutor.cs:547-550,1026-1060`（手上还有指令的，30 秒后报“作废失败”）
  - `Vehicles/VehicleExecutor.cs:214`（离线也能确认的例外，只给“人已删了换层记录”的车）
- 触发步骤
  1. 车跑在主轨道上断电或通讯板坏了。离线，占用冻结：脚下的格加上已放行的那一串。
  2. 人把车推走，在页面上登记新位置。
  3. 内核发作废，执行器看车不在线，不确认。20 拍后内核拒绝：“没有收到适配层作废确认”。
  4. 再点多少次都一样。手上指令没结束的也一样，30 秒才有结果，内核先超时。
- 后果：这一串主轨道格、它占的通道和提升机一直锁着，后面的单绕不过去就停线。只有把车重新上电连回来才放得开；车坏了送修就没有出口。停用（转维护）也不放占用。
- 源头：登记要的是“车不会再动”的证据，而确认只能由在线的车给。断电的车给不了，又没有让人来担保的入口。
- 已反查
  - 离线且身上没有路线、没有残余的车可以直接登记（`:212`），不受影响。
  - 自动恢复要车报空闲，离线时不会有。`AutoRecoverOnReconnect = true` 时掉线也不转维护。
  - `内核两份评审-核实结论.md:37` 写“离线且不在轿厢的照旧全放”，说明当时以为离线车登记得了，实际走不到。
  - 测试 `Lift.Tests/LiftRuleTests.cs:127-131` 只测了“断电、在轿厢里、先删了换层记录”这一种。
- 改法（要用户确认）：人工登记时车不在线的，执行器把手上的指令记成已取消、清掉路线，直接确认；车再连上来时按上报位置重新核对。
  把 `:214` 那个例外的条件从“删过换层记录”放宽成“车不在线、并且是人登记的”。自动恢复、一键登记不放宽（一键登记本来就跳过离线车）。
  风险要在页面上提示：登记前确认车已断电或已移走。

---

## B-04【中】托板升着、没检测到货的空闲车，派车不派它，堵车处理却会叫它让路

- 位置
  - `Strategies/Execution/DispatchCoordinator.Waits.cs:222-228`（`PinnedCars` 只收了 `UnknownGoods`，没收 `Carrying == null`）
  - 对照 `Strategies/Snapshot/StrategySnapshotBuilder.cs:136`、`DispatchCoordinator.Jobs.cs:665-668`（派车侧两种都算“货来历不明”，不派并报警）
  - `Runtime/EvasionService.cs:331-334`（`CanStepAside`）、`:235-242`（`GoAsync`，按 `v.Load` 决定算不算载货）
  - `RCS.Infrastructure.Connection/Kernel/Galaxis/GalaxisVehicleCodec.cs:63`（托板在上位、开关报无货 = 说不清，内核沿用原来的“空车”）
- 触发步骤
  1. 人工原地取货，有货开关坏了或空顶。托板在上位，车上可能真有货。车没有作业，内核记的载货状态还是“空车”。
  2. 派车侧报警“托板在上位，没有检测到货，不派新任务”。
  3. 这台车挡住了别的车。`JamResolver` 判它“停着没事”，换路不成就叫它让。
  4. `CanStepAside` 通过。停点和路线按空车算，可以停在有货的货位、从有货的货位下面穿过去。
- 后果：给车发的行走指令写“不带货”，和托板在上位对不上，按 `内核全流程评审.md:346` 的记录，车会报任务异常。每换一个停点再报一次，挡路的问题也没解决。
  如果车不拒绝这条指令，就是升着托板从货下面过，会撞货。
- 源头：两处各写了一遍“货来历不明”，条件不一样。
- 已反查
  - 桩上的车、有作业在取放货的车、待人工的车已经在别处排除，只漏这一种。
  - `内核全流程评审.md:203` 的第 4 条只改了“不派新单”；`:448` 写了 `PinnedCars` 应包括“货来历不明的”，代码没做全。
  - 驮着自己那一单在等的车（`Holding`）载货状态是“载货”，不受影响。
- 改法：`PinnedCars` 里把 `v is { IdleConfirmed: true, Carrying: null }` 且不在 `Holding` 里的也算进去。最好和派车侧共用同一个判断。

---

## 待确认

1. **没有任务的空闲车停在单通道里，不算占着通道。** `LeaseService.ReconcileLeases`（`:92-95`）在路线结束后就放掉通道，别的车可以进外侧的格，把它关在里面。
   字面上违反“前车整车开到主轨道后车才能进”。但注释写明是有意的（“停驻车只靠物理占用挡路，免得锁死”），派车前也会先叫它离开（`ClearLaneAsync`）。两车不会挨着，最多要多让一次。
   还差：用户确认这条规则管不管没有任务的停着的车。
2. **横着的层间线，进线前的站台检测可能只管到最里面一格。** `PermitService.PortBlocker`（`:49`）用通道来认“站台口”，通道只由竖着的格组成（`SiteMapBuilder.BuildLanes`）。
   层间线是横的、又有 2 格以上时，外面那格不检测就能开进去，车会停在线里等。“一条线一台车”不受影响，它用的是 `SpotMap.LiftOfLine`。
   还差：现场地图里有没有这样的层间线。有的话改成用 `LiftOfLine` 认口。
3. **后端崩溃后，有一台车一直没连回来时，可能全场停放行。** 前车让出一格只在内存里、还没写库，后车在同一条消息里已放行进这一格并写了库，这几毫秒里进程崩掉。重启后库里两车占用相交。
   前车连不回来时，`CheckInvariants` 会让全场（包括别的层）暂停放行；前车又因为 B-03 登记不了。窗口很小，没复现。
   还差：用 `KernelRestart.Tests` 的断点办法试一次。B-03 改了以后，人就能解开。
4. **B-04 里车收到“不带货”的行走指令、托板又在上位时，是不是一定拒绝。** 依据是以前的记录，没有协议原文。现场确认后可以定级：一定拒绝就是中，不一定就是高。

---

## 按重点逐条核对（没发现问题的）

- **两车同格、挨着、迎面**：先查别的车的全部占用（已确认到已放行、车尾、残余、越界格），再查通道内前后一格。通道锁进门申请，同一通道一次一台；双通道跟车要前车单向往另一头走、离要停的格 2 格以上。
- **绕过入口**：续程、让路、排队重试、换路、充电、人工移车、重启续算，都要重新提交路线再逐格放行，没有直接改已放行步的地方（`GrantedStep` 只在 `CommitGrant` 里前进）。
- **重启**：重启前的路线不续跑，占用按库里的保持，等车报空闲再收成一格。放行先写库再告诉车。
- **一条层间线一台车**：`OnLine`、`ComingOut` 对取货、放货、换层都查，已在线里的不受限。目标层线上有车时，换层的车在轿厢里等。
- **提升机**：第 1 步就占住，报“换层结束”才放；换了路线还要乘同一台的，旧的结束报告不会误放。
- **释放**：只有位置确认、有效停稳证据、人工登记会缩小占用。没发现提前放掉的。漏放的就是 B-03。
- **算路和放行的占用**：放行比算路严（通道锁、在走的车前后一格，算路不看）。差别只会让车多等，由堵车处理解开，不会多放。提交路线时会用最新占用重查一遍。
- **载货、空车过有货格**：算路和放行两处的判断一致，包括同组货位、起点格、终点格。放完货先改货位、再放通道，中间没有空档。页面改货位状态会同步给内核。

## 读过、没发现问题的文件

从头读完：
`Runtime/` 下 `Planning.cs`、`PlanningView.cs`、`PermitService.cs`、`LeaseService.cs`、`ResourceLedger.cs`、`ReservationTable.cs`、`RouteDispatcher.cs`、`RouteLifecycle.cs`、`RouteStateRules.cs`、`LiftZone.cs`、`RoadSegments.cs`、`GoodsState.cs`、`ExecutionTracker.cs`、`ExecutionTracker.Position.cs`、`PositionOrdering.cs`、`VehicleRuntime.cs`、`VehicleFlags.cs`、`EvasionScoring.cs`（含 `SpotMap`）、`RuntimeContext.cs`、`RequestTracker.cs`、`LivenessMonitor.cs`、`JamResolver.cs`、`SiteRuntime.cs`、`SiteRuntime.Loop.cs`；
`Models/Types.cs`、`Models/SiteMapModels.cs`、`Services/SiteMapBuilder.cs`、`Adapters/DeviceTaskSplitter.cs`、`FourWayModelAdapter.cs`、`FourWayEvasionGenerator.cs`、`PortGate.cs`。

读过、有上面问题的：`RecoveryService.cs`（B-01）、`VehicleLifecycle.cs`（B-03）、`EvasionService.cs`（B-04）。

只看了和本范围有关的部分：`VehicleExecutor.cs`、`VehicleExecutor.Lift.cs`、`TcpVehicleGateway.cs`、`StoreQueue.cs`、`KernelSessionFactory.cs`、`KernelSession.cs`、`KernelManualCommandHandler.cs`、`BusinessBridge.cs`、`SiteRuntime.RequestLife.cs`、`SiteRuntime.Liveness.cs`、`DispatchCoordinator` 的 `Waits`、`Yield`、`Jobs`。

没看：`Trial/SnapshotTrialPlanner.cs`（派车试算用的搜索，不参与放行）。
