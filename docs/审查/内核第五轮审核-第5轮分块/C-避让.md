# C 避让和堵车（第五轮第 5 轮）

只读代码，没编译、没跑测试、没复现。共 6 条：中 2、低 4。没发现撞车、送错货一类的问题。
K = RCS.Domain.Kernel。

## C-1 中 驮货等待的车被叫去轨道上让路，停在离停点一格的地方，再也不动，也没提示
- 位置：K/Runtime/PermitService.cs:45-53（PortBlocker）；K/Runtime/EvasionService.cs:235-242（GoAsync 空闲分支）
- 触发步骤：
  1. 车取完货，终点还不能放，终点是货位（移库单，或入库单取完货没有空位可去、还停在原地）。车没再提交过“去等待点”，车上的 ServiceClaim 还是取货时记的这一单。送货途中被撤回（HoldOff）、还没去等待点的车也一样。
  2. 别的车被它挡住。平常的停点都没有，进“放宽停车限制”，选中一格轨道（驮货车只能停空货位，快满仓时容易这样）。
  3. GoAsync 发的路线用途是 BusinessMove，作业号是这一单，终点是轨道格。
  4. PortBlocker 看到“作业号 = ServiceClaim、终点不是货位、不是临时退让”，把这格轨道当成站台口。
  5. 这一单终点是货位，永远不在 OpenPorts 里（Waits.cs:74 只放站台的单），最后一格一直回 PortClosed。
- 后果：
  - 车一直是“作业中”。DriveHoldingAsync 要车空闲才往下走（Holding.cs:44），终点能放了也不送。
  - 堵车处理不管等站台的车（JamResolver.cs:63）。
  - 没有提示：Waits.cs:290 跳过驮货等待的单，Waits.cs:493 又跳过 PortClosed。终点能放以后，界面上什么原因都没有。
  - 要人取消这台车的路线才恢复。
- 源头：“去等待点”提交时会把 ServiceClaim 清掉（SiteRuntime.cs:313），内核自己叫让路不走这个入口，没清。PortBlocker 注释写了“临时让路不管”，但只排除了 TemporaryEvasion。
- 已反查：
  - 终点是站台口的单，站台能放后会自己放行，不会一直卡。
  - 派车层自己选的轨道停点（PickParking）经 SubmitMove，会清 ServiceClaim，没问题。
  - 它再挡住别人时能被再叫一次（那次是临时退让，能走），但让完回原终点又停在同一处。
  - 生产固定 CheckStations = true（KernelSessionFactory.cs:226），所以会走到。
- 改法：GoAsync 空闲分支提交成功后把 v.ServiceClaim 清空，和 SubmitEnterAsync 一致。不用改 PortBlocker。

## C-2 中（概率低） 算路正好跨过一拍，被当成“没办法”，场上不变就不再试
- 位置：K/Runtime/JamResolver.cs:186-219；K/Runtime/RouteDispatcher.cs:195；同类：EvasionService.cs:420
- 触发步骤：
  1. 车 A 驮着货，被故障车挡住停下，绕得过去。
  2. 堵车处理给 A 换路。算路开始和提交之间拍号加了一（1 秒一拍，算路几毫秒到几十毫秒）。
  3. CheckCommit 因“拍变了”拒绝，ReplanAsync 返回 false。
  4. 后面的办法也不行（坏车叫不动），记 Hopeless = 现在的场面。
  5. 以后每拍场面一样，第 162 行直接返回，不再算。
- 后果：
  - 有路却一直停着，直到这一层有别的车动、货变或任务变。这一层只有这两台车时可能一直停。任务上有“被某车挡住”的提示。
  - 没取货的单会被多放回一次，还计入“放回 3 次停派”。
- 源头：晚点重排（JamResolver.cs:257）和排队重试（LivenessMonitor.cs 的 RetryPendingAsync）都把“跨了拍”当没算过，UnblockAsync 漏了。RetryContinuationAsync 也漏：跨拍也记 NoWayVersion，会误报“没有路走”，没取货的单被放回（低）。
- 已反查：排队的车（没有路线）另有每拍重试，能自己好。有路线停在放行末端的车只有堵车处理会给它换路，没有别的兜底。
- 改法：UnblockAsync 开头记下拍号；试完都不行、但拍号已变，就和“路线号没取到”一样直接返回 false，不记 Hopeless、不报派车层，下一拍再来。RetryContinuationAsync 照 RetryPendingAsync 的写法排除跨拍。

## C-3 低 空闲车让位走到一半停下，又挡着同一单，不再叫它
- 位置：K/Strategies/Execution/DispatchCoordinator.Yield.cs:120-121
- 触发步骤：
  1. 空闲车 C 停在待派单 J 的通道里，自己做不了 J（例如电量不够接单）。派车层叫它让位，记为“已出发”。
  2. 走到一半，移动被撤掉（人工取消、断线后按实际位置恢复），C 停在同一通道的另一格。或者 C 停到了 J 的另一条通道（放货那头）。
  3. 原因文字还是“J 的巷道里停着它”。记录里已出发、格也变了，被当成“已经让开”去掉。
- 后果：J 还在待派期间不再叫 C。J 一直派不出去，等 C 自己去充电或接了别的单才好。
- 源头：用“离开了原来那一格”代替“离开了要让的通道”。
- 已反查：
  - 停在原格不动的会再叫（旧编号 13.2 已改），换了格的没管。
  - 被堵死放回的有 JammedIdle 兜底，人工取消、断线恢复的没有。
  - C 能做 J 时会直接派给 C，所以少见。
- 改法：格变了、但现在又因同一单要它让的，按“没让成”算：把记录的格换成现在这格，场上变了就再叫。

## C-4 低 挡路的车自己动不了，任务上却写“等它让开”
- 位置：K/Strategies/Execution/DispatchCoordinator.Waits.cs:458（JamWait）、132-138（RefreshStuck）、201-209（HintCannotYield，在 Yield.cs）
- 触发步骤：驮货车 A 被空闲车 B 挡住。B 电量低于关机保护线，或车上的货来历不明，或正在人工取放货。内核不叫它让（PinnedCars），A 的提示是“路上被车 B 挡住，等它让开”。
- 后果：B 不会让，A 一直等，提示没说要人处理。
- 源头：“叫不动的车”有两份名单：PinnedCars（Waits.cs:222）和 _stuck。提示只看 _stuck。
- 已反查：HintCannotYield 能把原因换成“电量太低”，但只对派车层叫过让位的车有效；A 已取货，不会放回，B 停在货位里就没人记。
- 改法：JamWait 遇到在 _traffic.Pinned 里的车，按原因写（电量低用现有的 LowPower，其余写待人工）。

## C-5 低 去充电、让位、去等待点的车停滞了，没有提示
- 位置：K/Strategies/Execution/DispatchCoordinator.Waits.cs:305、489-491
- 触发步骤：车去充电（或让位、离桩、驮货去等待点），有放行却不往前走，内核判为停滞。
- 后果：“有路可走却没往前走”只写在正在取送货的搬运单上（290、305 行）。HintHalted 要“放行已走完”才算停下，停滞的车放行没走完，被跳过。车上什么都不显示，只有日志。
- 源头：停滞提示只写了任务，没写车。
- 已反查：全仓库读 VehicleView.Stalled 的只有 305 行。挡住别的车时，别的任务会提示被它挡住。
- 改法：HintHalted 里加一句：v.Stalled 且 TaskOf 为空，写进 _carHalts。

## C-6 低 楼层图上，两种“被挡住”不显示是哪台车
- 位置：K/KernelFloorTraffic.cs:65-66、73
- 触发步骤：车停在通道里，因为前面隔一格有别的车（保护格，PermitService.cs:192-195）；或者因为层间线上已有一台车（PermitService.cs:198）。原因都是 Occupied。
- 后果：第 66 行要求挡路车正压着冲突那一格。这两种情况它在旁边或线里别的格，被滤掉，楼层图不画挡路关系。任务上的提示是对的，不影响调度。
- 源头：把 Occupied 只理解成“压着这一格”。
- 已反查：LaneDirection、ResourceBusy 不走这个过滤，正常；测试只测了压着同一格的。
- 改法：等待中的已经用等待图核对过，不再要求压着那一格。

## 待确认
1. C-2 多久碰到一次。还差：现场内核循环一次算路的耗时。按几毫秒估，单次不到 1%。
2. C-1 选中轨道的机会有多大。还差：现场快满仓时每层空货位数。用测试可以直接造出来：小地图，空货位都被占，驮货车停在通道里挡住别的车，SetPorts 给空集合。

## 查过、没问题的重点
- 两台车来回让：执行过的办法按“位置、目标、载货”记，离终点更近才清，次数有限。
- 叫了不能动的车：故障、离线、待人工、低电量、在桩上、在轿厢里、正在取放货都排除了；驮货等待的可以叫，符合规则。
- 让路途中：来新任务会拒绝，不丢旧请求；取消会连续程一起撤；断线回来接着去停点或直接回原终点；重启按空闲证据收成脚下一格，由派车层重新提交。
- 停点：层间线和线口对着的格，放宽时也不选；平时避开已派任务的整条通道。放宽后可停任务要用的通道，是原定做法。
- 多层让车：先动最外面的，中间一步没成就停，下一拍按新场面重算。
- 停着的车还占着提升机时一直等，不处理：旧编号 29.3，已定。
- 低电量的挡路车先去充电：旧编号 13.6，已定。

## 读过、没发现问题的文件
EvasionScoring.cs、LivenessMonitor.cs、RequestTracker.cs、SiteRuntime.cs、SiteRuntime.Loop.cs、SiteRuntime.RequestLife.cs、KernelApi.cs、VehicleLifecycle.cs、VehicleStateRules.cs、Models/Evasion.cs、EvasionAdvisor.cs、SegmentAdvisor.cs。
交界处另看了 PermitService、RouteDispatcher、LiftZone、LeaseService、PutBackGuard、PlanningView、RoadSegments、DispatchCoordinator.Holding。
ExecutionTracker 只看了“空闲证据恢复”一段和位置处理的开头，没全读。
