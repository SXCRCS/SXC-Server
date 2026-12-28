# E 接口和后台（第五轮第 5 轮，只读代码，没编译、没运行、没连库）

合计：高 0、中 9、低 7。都是读代码得出，没有复现。
缩写：CTC = `RCS.Presentation.Rest/Controllers/pubic/(e.g.)CreateTaskController.cs`；IDC = `RCS.Infrastructure.Interface/Wms/IntermediateDbClient.cs`；Controllers = `RCS.Presentation.Rest/Controllers`。
前提：WMS 是走 HTTP 接口（CTC）还是直接写 `IO_CONTROL`，代码看不出来。`Startup.cs:140-142` 把“非新松 WMS”的上报作业都关了，像是走中间表。E-07、E-08、E-14、E-15、E-16 只在走 HTTP 时发生。

## 一、疑点结论

**疑点 7：成立。** 权限只在 `MenuFilter` 查，没标 `[Menu]` 的直接放行（`Seedwork/MenuFilter.cs:15-18`）。`AuthenticationMiddleware` 只查登录。领域层的命令里没有“当前用户有没有权”的判断。见 E-01。

**疑点 8：代码成立，默认不起作用。** `BlacklistMiddleware.cs:18-20` 先信 `X-Real-IP`、`X-Forwarded-For`。但按建库脚本，锁 IP、锁账号的次数都是 0（不锁），黑名单平时是空的。现在的实际影响只有日志 IP 可以假、头太长会让操作失败。见 E-10。

### 写接口清单

“领域核对”只指业务状态核对（设备在不在、单子能不能取消），没有一个核对权限。

| 接口 | 菜单权限 | 领域核对 | 匿名能调 | 操作人记录 |
|---|---|---|---|---|
| POST kernel/start、stop | 有（调度台） | 有 | 否 | **没记**（没有 `[Log]`，命令也不带操作人） |
| POST kernel/manual | 有（调度台或监控） | 有 | 否 | 有，取登录账号 |
| POST users、PUT users/{id}、POST users/batch、DELETE users/{id}/password | **无** | 重名、存在 | 否 | 系统日志 |
| PUT users/current/profile、POST/PUT current/password、POST current/messages/batch | 不需要（只改自己） | 有 | 否 | 系统日志 |
| POST roles、PUT roles/{id}、POST roles/batch、POST roles/{id}/menu | **无** | 重名、存在 | 否 | 系统日志 |
| POST params | **无** | 有：`PARAM_VALID` 为 NULL 的不让改 | 否 | 系统日志 |
| POST devices/{id}/command | **无** | 设备存在 | 否 | 系统日志；启停另记账号 |
| POST instructions（建、重发、自定义报文） | **无** | 设备或指令存在；自定义报文直接写 PLC | 否 | 系统日志 |
| DELETE instructions/{id}（完成、取消） | **无** | 有，内核在用的拒绝 | 否 | 有，含结果 |
| POST rmstask | **无** | 有 | 否 | 系统日志；内核操作记录写 legacy-ui |
| PUT forbidden、forbidden/{id} | **无** | 有，但失败不返回（E-03） | 否 | 系统日志；内核操作记录写 legacy-ui |
| PUT cells/{id} | **无** | 无（E-04） | 否 | 系统日志；内核操作记录写 manual |
| PUT deviceroute/{id} | **无**（只读的 corridors 反而有） | 无 | 否 | 有账号 |
| POST control（人工申请选点） | **无** | 查得到条码 | 否 | 系统日志 |
| PUT control/{id}、PUT controlhis/{id} | **无** | 改到行数 | 否 | 系统日志 |
| POST/PUT/DELETE api/{resource} 通用增删改 | **无** | 没配任何映射，调了就报错 | 否 | 系统日志 |
| POST wcs/thirdParty/receiveWmsTask、changePriorityWmsTask | **无** | 有 | **能** | 只有接口日志、文本日志，没记来源 IP |
| POST wcs/thirdParty/cancelWmsTask | **无** | 状态 ≤7 | **能** | “取消人：WMS” |
| POST wcs/thirdParty/updateStationModel | **无** | 无（E-02） | **能** | 只有文本日志 |
| POST/DELETE sessions | 不需要 | 有 | 能（登录登出，正常） | 有 |
| POST kernel/reset、reset-login、reset-logout | 不需要 | 开发环境 + 本机 + 单独登录 | 能，但有三道限制 | 文本日志 |

读接口里值得注意的：GET params 登录就能读任意参数（E-05）；GET logs、GET interfaces、GET users 登录就能读；SignalR 的 monitor 不用登录就能收到全部设备状态。

## 二、问题

### E-01【中】用户、角色、设备、指令等写接口只要登录就能调（疑点 7，原 D-A1）
- 位置：`UsersController.cs:246-331`、`RolesController.cs:49-152`、`DevicesController.cs:74`、`InstructionsController.cs:61,91`、`RmsTaskController.cs:62`、`ForbiddenVehiclesController.cs:44,62`、`RCSCellController.cs:43`、`RmsDeviceRouteController.cs:54`、`RmsIOControlController.cs:67,89`、`RmsIOControlHisController.cs:63`、`ParamsController.cs:32`。
- 触发：1）用只有“报警”菜单的账号登录，拿到 Token。2）直接调 `POST api/roles/{自己的角色}/menu`，填上全部菜单号。3）之后所有页面和内核人工操作都能用。或者直接调 `POST api/instructions`（id 为空）给 PLC 发自定义报文。
- 后果：普通账号可以给自己加权限、重置别人的密码、完成或取消单子、停车、写 PLC。前端不显示按钮，挡不住直接调接口。
- 附带：首次改密、密码过期也只在 `[Menu]` 接口里拦（`NavigateCommandHandler`）。没改初始密码的账号也能调上面这些接口。
- 源头：`[Menu]` 是后加的，只给内核和查询接口标了。
- 反查：中间件、`ActionFilter`、应用层、领域命令都没有权限判断。`ParamsController` 写这一项影响小：建库脚本里的参数 `PARAM_VALID` 都是 NULL，改不了。
- 改法：给上面的接口标 `[Menu]`，沿用现有写法。一个接口几个页面都用的，把这几个菜单都写上。菜单地址先和 `T_SYS_MENU` 对一遍，配错会挡住现场操作。

### E-02【中】不用登录就能改任意一个数字型字典；同一模式重复推回失败（原 D-A2 的剩余部分）
- 位置：CTC:296-326；`RCS.Domain.Device/CommandHandlers/StationModeCommandHandler.cs:38-61`；`DictDataRepRepository.cs:120`；`(e.g.)ErpClient.webapi.cs:76`（`UpdateStationModelReport`）。
- 触发 A：匿名调 `updateStationModel`，`stationNode` 填字典名，例如“不分配任务的电量”，`inOutModel` 填 0。处理程序只要求字典里有这个名字且是数字，直接改库。
- 触发 B：站台已经是这个模式，再推一次。`mode != command.Mode` 不成立，`res` 一直是 false，回“更新模式失败”。
- 触发 C：改完还要往 `appsettings.json` 里别的项目的外部地址发一次请求。连不上时，出错处理里取错误信息前 40 个字，中文系统的提示不到 40 字会再抛错，整笔回滚，接口回 500。
- 后果：A 改掉的充电门槛等，内核下次启动读字典时生效，车的派车条件就变了。B、C 是回复和实际不一致，或者根本改不成。
- 源头：站台模式和系统字典放在同一张表，接口没有核对传来的是不是站台。
- 反查：前面没有别的校验，命令只查“不为空”。`Kernel:Charging:ChargeThresholdDict` 指的就是这个字典名。
- 改法：先问用户这个接口还用不用。不用就删（连同往外发的那一段）。要用就先核对是站台设备，已经是这个模式的回成功，并加来源限制。

### E-03【中】停用、启用单车失败，页面照样显示成功（原 D-E4，现在页面还在用）
- 位置：`ForbiddenVehiclesController.cs:65-74`；`RCS.Application.Command/Implements/DeviceService.cs:63-70`；`ManualForbiddenSingleVehiclesCommandHandler.cs:39-45`；前端 `vehicles.component.ts:396-416`、`monitor.component.ts:1260`。
- 触发：1）在车辆页点“停用”。2）内核拒绝：车还没登记，或执行时库慢出错（`KernelManualCommandHandler.cs:66-71,128`）。3）处理程序把原因放进通知，应用层没返回，接口固定回 200。4）前端提示“成功”，并在保持时间内按“已停用”显示。
- 后果：人以为车停用了，实际还会派车。有人进巷道时有危险。
- 源头：`ManualForbiddenSingleVehicles` 没有返回值，通知丢了。`ManualForbiddenVehicles`（全部停用）同样，但前端没在用。
- 反查：`kernel/manual` 的停用会返回失败，但这两个页面没走它。前端的失败提示靠状态码，200 就不提示。
- 改法：`ManualForbiddenSingleVehicles` 照其它方法返回 `Failure`，接口失败回 422。`ManualForbiddenVehicles` 一起改。

### E-04【中】改货位有无货：内核没改到也显示成功，再点一次也同步不过去
- 位置：`RCSCellController.cs:46-54`；`ManualUpdateCellStatusCommandHandler.cs:38-57`；`CellCommonRepository.cs:167-171`；前端 `bin.component.ts:85`。
- 触发：1）在监控页把货位改成“有货”，库改成功，同步内核时出错或被拒，只写一行日志，接口回 200。2）人发现不对，再点一次“有货”。3）库里已经是有货，`cell_status != 新值` 不成立，改到 0 行，走“失败”分支，**不再通知内核**，接口还是回 200。
- 后果：库里有货、内核当空位，直到重启或在那一格取放过一次。内核按空位算路、放行，载货车可能从有货的格下面过。反过来是空位一直不用。
- 源头：用“库里有没有变”决定要不要通知内核；两种失败都没返回。
- 反查：内核的有无货只在启动时整张读，之后只有取放货完成和这个入口会改（`SetGoodsStateAsync` 的 3 处调用），没有定时对账。第一步失败本身少见，所以定中。
- 改法：不管库里有没有变，都把状态同步给内核；内核没同步上时返回失败，提示原因。

### E-05【中】任何登录用户能读出超级用户的信息和默认密码（原 D-A6）
- 位置：`ParamsController.cs:19-25`；`RCS.Application.Query/Implements/AppService.cs:37-40`。
- 触发：登录后调 `GET api/params?key=super_user` 或 `key=default_password`。
- 后果：前一个返回超级用户的整条记录，里面有账号和不加盐的密码哈希，弱密码能反查出来。后一个是新建、重置用户时用的密码，能登录别人刚重置的账号。
- 源头：读参数不分能不能看。
- 反查：`GetParam` 直接读 Redis，没有过滤。前端只用了示例参数 `p1`。
- 改法：只让读 `PARAM_VALID` 不为 NULL 的参数（和写同一条规则）；接口按 E-01 标菜单权限。

### E-06【中】“人工申请选点”报给 WMS 的条码是 111111（原 D-E6，后果比当时写的重）
- 位置：`RmsIOControlController.cs:93-133`；IDC:639-652（646 行）、443-447。前端 `business-order.store.ts:225` 在用。
- 触发：1）业务单据页点申请，填设备和条码。2）接口把条码放在 `["Barcode"]`（大写 B）。3）写申请表时按 `"barcode"` 读，`JObject` 分大小写，读不到，用默认值 `111111`。
- 后果：WMS 收到的是条码 111111 的申请，不会给这个托盘派单，或者派错。页面提示“业务控制单已下发”。
- 另外两处不对：人填的设备没用上，申请的站台写成原单的终点；按条码找原单时不看状态、不排序，同条码有旧单时可能拿到旧单的任务号和终点。
- 源头：扫码器那条路的键是小写 `barcode`（`ScannerAbstractDriver.cs:118`），人工这条写成了大写。
- 反查：`SyncOutputCommandHandler` 只做整体转换，不改键名。
- 改法：键名改成 `barcode`；找原单只找没结束的。站台用哪个，见待确认 2。

### E-07【中】已取消、已完成的单号再推一次，回成功但不建单
- 位置：CTC:135-137；IDC:419-423、527-535。
- 触发：1）WMS 推单 A，人在 WCS 上取消，`IO_CONTROL` 里那一行变成 900，不删。2）WMS 用同一个单号重推。3）`GetByManageId` 不看状态，查到旧行，直接跳过，回 code 0。
- 后果：WMS 以为重新下了，WCS 不会做，货一直不动。起终点改了再推同号也一样，不提示。
- 源头：“建过”和“还在做”没有分开。
- 反查：结束的行只有关掉的 `WcsReportStatus` 会删。U-39 只解决了同号重复建单，没管这种情况。
- 改法：查到的单已结束（≥900）时回失败，写明“该任务号已取消 / 已完成”。没结束但起终点不同的，也回失败。

### E-08【中】一批里有一张不合格，前面的已经建了，却回整批失败（原 D-B1 的剩余部分）
- 位置：CTC:98-172。
- 触发：1）WMS 一次推 5 张，第 3 张终点写错。2）前 2 张已写库，第 3 张处直接返回 code 1。3）第 4、5 张没看。
- 后果：WMS 按整批失败处理，前 2 张车已经在做。WMS 换个单号重下，同一个托盘就有两张单。原样重发的话，第 3 张一直不过，第 4、5 张永远下不来。
- 源头：边校验边写，而且回复里没说哪几张成功了。
- 反查：原样重发时前 2 张会跳过，不会重复建，这一点没问题。
- 改法：先把整批全部校验完，有一张不合格就整批不建。写库中途失败时，回复里写明已建的单号。

### E-09【中】PLC 通讯后台启动时出错没有任何提示，也不重试（原 D-E7 的剩余部分）
- 位置：`Backgrounds/SiemensPlcBackground.cs:21-34`；`Seedwork/BackgroundService.cs:35-56`；`SiemensPlcConnection.cs:31-39`。
- 触发：启动时读设备表出错，或某台设备的参数里没写 `server`（`_opcUaClient.ContainsKey(null)` 抛错）。
- 后果：所有输送机、穿梭车、扫码器都没连，日志里没有一行原因，要重启。停机时 `_finalizer` 是空的，`await null` 再抛一次空引用。
- 源头：外层 `BackgroundService<T>` 只把内层启动起来，内层后来出的错没人看，.NET 自带的“后台出错就停机”也不起作用。
- 反查：`GalaxisTcpBackground`、`KernelBackground` 自己接了异常，只有这个和 `InitDictdateBackground` 没接。OPC 服务连不上时连接类自己会不会重试，由 PLC 部分审。
- 改法：在 `BackgroundService<T>` 里统一看内层任务，出错记日志。`SiemensPlcBackground.StopAsync` 先判空。

### E-10【低】来源 IP 可以由请求方自己填（疑点 8，原 D-A3、F5）
- 位置：`BlacklistMiddleware.cs:18-20`；`ActionFilter.cs:40-47`；`T_SYS_LOG` 建表脚本 `LOG_IP varchar(20)`；`SecurityRepository.cs:23-34,80-85`。
- 触发 A：请求头带 `X-Real-IP: 任意值`，操作日志里的 IP 就是假的。
- 触发 B：`X-Forwarded-For` 有两个地址，超过 20 个字。写日志在执行操作之前，写不进去就回 500，所有带 `[Log]` 的操作都做不了。
- 触发 C：把 `address_security` 设成大于 0 之后，换着 IP 填就绕过封锁；填别人的 IP 连续登录失败，就能把那台机器封掉。
- 后果：默认配置下只有 A、B。开了封锁后，被封的 IP 没有解封入口：登录不了就不会清；手工删了库，Redis 里还留着，重启也不删。
- 反查：建库脚本 `account_security`、`address_security` 都是 0。现场值不知道。
- 改法：只用连接地址。真有反向代理时，用 .NET 自带的转发头中间件，只信配置里写的代理地址。加载黑名单时先清掉旧的。

### E-11【低】收回角色的菜单后，已登录的人还能用；全部收回的，重新登录也还能用
- 位置：`UserRepository.cs:195-228`；`SessionRepository.cs:117-126`；`RCS.Domain.Basic/EventHandlers`（没有改权限、改用户角色后的处理）。
- 触发：1）用户登录过，Redis 里记着菜单和版本号。2）管理员把他的角色菜单全清掉。3）用户重新登录，算出来是空的，`if (result.Count > 0)` 不成立，版本号不加，旧记录还算有效。
- 后果：该收回的权限没收回。只收回一部分的，要等重新登录或访问了一个没权的页面才生效。
- 改法：空的时候也加版本号；改角色菜单、改用户角色后把相关用户的版本号加一。

### E-12【低】停机时事件总线先关，后面还在做的回写会报错回滚
- 位置：`Startup.cs:43-159`（后台和 Hangfire 先登记，`EventBus` 后登记）；`EventBus.cs:93-97`；`SyncOutputCommandHandler.cs:53`。
- 触发：1）.NET 8 按登记的反顺序停：`EventBus` 先停并关掉通道，然后才是 Hangfire、PLC、内核。2）这段时间里任何一次 WMS 回写，最后记接口日志时 `WriteAsync` 抛“通道已关闭”，整笔回滚。
- 后果：停机时日志里有一串报错，最后几笔进度没写进去，重启后再补。没查到会因此重发 PLC 指令：写 PLC 之后没有回写 WMS 的步骤。
- 源头：登记顺序。
- 改法：把 `EventBus` 挪到最前面登记，让它最后停。

### E-13【低】内核操作记录里，停用车、改货位、旧页面移车看不出是谁
- 位置：`KernelManualRoute.cs:16`（固定写 `legacy-ui`）；`ManualUpdateCellStatusCommandHandler.cs:48`（固定写 `manual`）；`KernelController.cs:54-66`（启停内核没记人）。
- 后果：“业务操作日志”页面上这几类操作的操作人是固定字，要去系统日志按时间对。启停内核哪里都没记。
- 改法：和启停设备、路径一样，把登录账号一路传进去；启停内核加 `[Log]`。

### E-14【低】`tasks` 没传或字段名写错，回成功
- 位置：CTC:98、172。`rm.tasks ?? Array.Empty<Tasks>()`，空的就直接到最后回 code 0。
- 触发：WMS 把 `tasks` 写成 `task`，或传空数组。
- 后果：一张单都没建，WMS 以为下成功了。对接阶段容易碰到。
- 改法：空的回“tasks 不能为空”。

### E-15【低】“等待超过 15 张就不收”从来没生效过
- 位置：CTC:92-96；`(e.g.)SyncOutputExecutingEventHandler_WCS_GetTasksWhichWaiting.cs:23`；IDC:118-140。
- 触发：查询返回的是 `IEnumerable<JObject>`，接口用 `as JArray` 接，永远是 null，数量判断不成立。
- 后果：没有限流，WMS 推多少收多少。测试没发现，因为假数据直接给了 `JArray`（`tests/WmsApi.Tests/Program.cs:112`）。
- 注意：直接修好会带来新问题。这个判断连入库单也一起拒，出库堆着时入库推不进来，已经建过的单重推也被拒。
- 改法：先问用户要不要限。生产上是大批量，不要就删掉这段。要的话只限出库、移库，而且放在“已经建过”的判断之后。

### E-16【低】同一个优先级再推一次，回“不能修改优先级”
- 位置：IDC:554-560（`CONTROL_TASK_LEVEL != value`）；`ManualPrioritizeCommandHandler.cs:34-38`。
- 触发：WMS 没收到回复，把同一个优先级再发一次。改到 0 行，当失败回滚。
- 后果：实际已经是这个优先级，WMS 却收到失败。
- 改法：去掉“不等于新值”的条件，按有没有这一行判断。

## 三、旧账：`D-应用层与接口.md` 优先清单

| # | 内容 | 现在 |
|---|---|---|
| 1 | C1 通知残留让后面的命令回滚 | **已改**：`RunEach` 每张前先清，出错只影响自己。`CommandBus` 仍按总数判断，但请求、作业、输送机上报都不再受影响。`AutoConnectTcpCommandHandler` 还没有清，属于不动的老收车线 |
| 2 | B1、B2、B3 WMS 接口 | **大部分已改**：占号原子、出错放号、失败如实回、站台改成查路径、入库起点格式、判空。剩整批部分成功（E-08） |
| 3 | A1 接口权限 | **部分已改**：内核启停、人工命令有了；用户、角色、指令、设备等**还在**（E-01） |
| 4 | C2 事件总线 | **已改**：一条出错只回滚自己，循环不退出。剩停机顺序（E-12） |
| 5 | E7 后台循环 | **内核已改**：三个循环都接住异常。PLC 后台**还在**（E-09） |
| 6 | A2、A3 网络边界 | 直接写 PLC 的两个匿名接口**已删**；匿名和 IP 可伪造**还在**（E-02、E-10） |
| 7 | D4 日志里的明文密码 | 代码**还在**，但前端建用户、改用户都不传密码，现在不会触发，可以不改。A6 参数能读出默认密码**还在**（E-05）。改密失败把原密码返回给本人，**还在**，影响很小 |
| 8 | D6 配置里的明文密码 | **还在**：`appsettings.json:199`、`:204` 两个连接串；`RCS.Infrastructure.Hangfire/AuthorizationFilter.cs` 里写死的看板账号；`appsettings.json:450-453` 别的项目的外部地址。看板能删定时作业，而且排在黑名单之前（`Startup.cs:166`） |
| 9 | E1 时间过滤、E2 分页上限 | **都还在**：`Query/DeviceService.cs:461-470,519` 仍注释；`Page` 没有上限。前端现在不对控制单传时间条件，历史页走新接口（有 366 天上限），影响小 |
| 10 | D1、C3 错误出口 | **已改**：异常原文只写日志，对外是固定文字，死锁回 555 |

清单以外顺带看到的：
- 已改：A7 操作人取登录账号；MessageHub 不再同步等；B4 判空。
- 还在、影响小：A4 监控推送不用登录；A5 冻结判断在密码之后；E3 日期多算一刻；F3 密码不加盐；F4 能删自己、删有人用的角色；F5 Redis 先于库提交。
- 还在、可以不改：E5 的 `FromMember` 空请求体回 500；D2 每个请求读几次 Redis；C5 处理器排序。
- E4：三处还在，见 E-03、E-04。
- 不用改：B5 共用限流；D7 Swagger 名称。

## 四、后台作业会不会停、会不会重入

- **不会重入**：`DisallowConcurrentExecution` 用进程内标记。上一次没做完，这一次直接取消。出错也会放开标记。一库只连一个后端，进程内标记够用。
- **一张出错不拖累别的**：`RunEach`、归档、清历史都是一张一张接住异常。
- **上一次一直不返回就等于停**：后面每次都静默取消，不写日志。OPC 单次请求有 10 秒上限（`OpcUaClient.cs:124`），正常不会挂死，没有查到能一直不返回的路径，所以不列为问题。
- **清历史**做得久也没关系：超过 30 分钟 Hangfire 会再派一次，会被标记挡掉。

## 五、已知未改，不重复编号

- U-28 / A04-2：`cancelWmsTask` 还能取消没开始的单，和“WMS 不能取消任何单”字面不符。用户说过这个接口不会再用，只是留着。它也是匿名的；不用的话，建议和 E-02 的接口一起删或直接回拒绝。

## 六、待确认

1. **WMS 走 HTTP 还是中间表**。走中间表的话，CTC 四个接口都可以关掉，E-02、E-07、E-08、E-14、E-15、E-16 一起消失，匿名入口也没了。
2. **“人工申请选点”该报哪个站台**：人填的设备，还是原单的终点。
3. **现场 `T_SYS_PARAM` 的 `account_security`、`address_security`**：大于 0 时 E-10 升为中。
4. **现场前面有没有反向代理**：有的话 IP 取法要一起改；没设 `X-Real-IP` 时所有人是同一个 IP。
5. **Hangfire 的 Redis 有没有持久化**：定时作业只在启动时登记一次。Redis 数据丢了，拆单、发送、完成都不再跑，也没有提示，要重启后端。
6. **E-02 触发 C** 取决于服务器系统语言和错误文字长度，没有实测。

## 七、读过、没发现问题的文件

- `Program.cs`、`Seedwork` 的 `AuthenticationMiddleware`、`ExceptionFilter`、`StartupFilter`、`FromMiddleware`、`ConfigurationProvider`、`Fallback` 系列、`TextPlainInputFormatter`、`CustomAuthentication`（没有接口在用）。
- `Hubs` 三个；`Jobs` 八个；`KernelBackground`、`GalaxisTcpBackground`。
- `KernelController`（除没记启停人）、`WebReadController`、`WmsSimulationController`、`SimulationResetController`、`ApplyHisController`、`RmsTaskHisController`、`RmsInstructionController`、`VehiclesController`、`SessionsController`、`InterfacesController`、`LogsController`。
- `UtilitiesController`、`CrudService`：没有配映射，等于没启用。
- `RCS.Infrastructure.Hangfire` 其余文件。
- `RCS.Domain.Identity` 命令和事件处理；`RCS.Domain.App`、`RCS.Domain.Basic` 命令处理。
- `RCS.Domain.Seedwork` 的 `CommandBus`、`WorkUnit`、`BatchCommand`、`Notification`、`Register`。
- `InterfaceService`、`AppService`、`BasicService`、`IdentityService`、`MessageService`、`KernelService`、`SimulationResetService`。

没读：18 个 `SiemensPlcVehical*Background`（没启用）、`WcsReportStatus` 全文（没启用，只查了它删单的几处）。
