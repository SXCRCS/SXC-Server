# D-应用层与接口 审查报告

- 审查日期：2026-12-17
- 方式：只读审查，没有改代码，也没有编译或运行。行号以当前工作区为准（工作区里有未提交的改动）。
- 覆盖范围：
  - 应用层：`RCS.Application.Command/`、`RCS.Application.Query/`、`RCS.Application.Utilities/`
  - 接口层：`RCS.Presentation.Rest/`（Controllers、Hubs、Jobs、Backgrounds、Seedwork 中间件与过滤器、Program/Startup、`appsettings.json`）
  - 领域层：`RCS.Domain.App/`、`RCS.Domain.Basic/`、`RCS.Domain.Identity/`、`RCS.Domain.Interface/`、`RCS.Domain.Message/`、`RCS.Domain.Seedwork/`、`RCS.Domain.Shared/`
- 略过：提升机相关代码；Kernel 与 Device 领域内部（另有会话审查）。本报告只写这两部分与应用层、接口层交界的问题。
- 标记约定：
  - 严重度分高 / 中 / 低。
  - 「已核对」表示我对照源码确认过；「待确认」表示推测，需要运行或询问现场才能定。
  - 配置里的密码和连接串只写位置，不写原文。

---

## 一、Bug 与缺陷

### A. 鉴权与访问控制

**A1【高｜已核对】接口只校验"有没有登录"，不校验"有没有权限"**
- 位置：`RCS.Presentation.Rest/Seedwork/AuthenticationMiddleware.cs:36-64`
- 问题：中间件只调 `service.Authenticate(token)` 拿到会话就放行。菜单权限只在 `NavigateCommand` 里计算，只有前端路由守卫通过 `GET api/users/current/routes/{url}`（`UsersController.cs:124-145`）用到它，后端 API 不检查。
- 触发：任何能登录的账号（比如只读的操作员）直接调下面这些接口都能成功：
  - 用户管理：建用户 `POST api/users`（`UsersController.cs:246-261`）、删用户 `POST api/users/batch`（`:296-308`）、重置任意用户密码 `DELETE api/users/{id}/password`（`:316-331`）
  - 角色管理：改角色菜单权限 `POST api/roles/{id}/menu`（`RolesController.cs:136`）、删角色（`:99`）
  - 读写系统参数：`ParamsController.cs:20-42`，见 A6
  - 调度操作：启停内核和人工动作（`KernelController.cs:44/51/58`）、强制完成指令（`InstructionsController.cs:85-92`）、禁用全部车辆（`ForbiddenVehiclesController.cs:44`）、设备复位和禁用（`DevicesController.cs:50`）
- 结果：普通账号可以给自己建管理员账号、改权限、停调度，是纵向越权。
- 参考：`WebReadController` 已经在接口内调用 `auth.Navigate` 做菜单权限校验，是现成的写法。

**A2【高｜已核对】第三方接口全部匿名，可以直接写 PLC**
- 位置：`Controllers/pubic/(e.g.)CreateTaskController.cs:67,80,283,337,444,557,645,694`
- 问题：全部标了 `[Anonymous]`，没有 IP 白名单，也没有签名或 Token。
- 触发：局域网内任何人都能下发、取消任务，改站台模式，还能经 `submitAgvStatus` 和 `getStationStatus` 让 `_sdeviceCommandService.writeValue(...)` 往 PLC 写值（`:620`、`:502`）。
- 叠加 B2 的子串匹配缺陷后，可以写到非预期的设备号。

**A3【高｜已核对】黑名单和登录 IP 锁定信任客户端请求头，可以伪造**
- 位置：`Seedwork/BlacklistMiddleware.cs:18-20`
- 问题：IP 依次取 `X-Real-IP` → `X-Forwarded-For` → 连接地址，请求头的值由客户端控制。这个 IP 还被用于：
  - 登录失败计数和封禁：`LoginFailEventHandler_Security.cs:23` → `SecurityRepository.SignAddress`，超过阈值写进 Redis `blacklist`
  - 操作日志里的 IP：`ActionFilter.cs:46`
- 触发：
  - 暴力破解时每次换一个 `X-Real-IP`，IP 锁定就失效。
  - 反过来，伪造成现场 HMI 或调度台的 IP 连续登录失败，可以把那台机器拉黑（拒绝服务）。
  - 操作日志里的 IP 不可信。
- 附带问题：
  - `X-Forwarded-For` 可能是逗号分隔的多个地址，整串会被当成一个 IP。
  - `RemoteIpAddress` 可能为 null（进程内测试、某些代理），会抛空引用。

**A4【中｜已核对】SignalR Hub 完全免鉴权**
- 位置：`AuthenticationMiddleware.cs:39-41`（`HubMetadata` 直接放行）、`Hubs/MonitorHub.cs:22-31`
- 问题：`MonitorHub` 连接后立即推送全量设备状态，后续广播所有设备数据，不需要任何 token。
- `IdentityHub` 和 `MessageHub` 用查询串里的 `access_token` 找会话（`IdentityHub.cs:30`）。token 无效时 `ConnectCommand` 是否拒绝连接未核实（待确认，见领域子项 F4）。

**A5【中｜已核对】账号冻结判断放在密码校验之后，IP 维度没有拦截**
- 位置：`RCS.Domain.Identity/CommandHandlers/LoginCommandHandler.cs:30,38`
- 问题：
  - 先校验密码，再查 `AccountIsFrozen`。冻结后，用正确密码登录会返回 423，攻击者可以借此确认猜中了密码。
  - IP 封禁只靠黑名单中间件（受 A3 影响）。登录流程本身不检查 IP。

**A6【中｜已核对】任意登录用户可以读写任意系统参数，包括默认密码**
- 位置：`Controllers/ParamsController.cs:20-25`、`:32-42`
- 问题：
  - `GET api/params?key=...` 直接返回 Redis `param` 里的任意键，包括 `default_password`（重置密码用的默认值，见 F3）。
  - 返回值靠 `$"\"{...}\""` 手工拼 JSON，值里有引号或反斜杠时 JSON 损坏。
  - 写参数也只要登录即可。

**A7【中｜已核对】`KernelController` 的操作人由客户端传入**
- 位置：`Controllers/KernelController.cs:20-29`（`ManualRequest.OperatorId`）
- 问题：审计里的操作人可以伪造，应改为取中间件写入的 `session`。
- 另外：`KernelService.cs:46` 的 `Enum.TryParse` 没有配合 `Enum.IsDefined`，传数字字符串（如 `"999"`）也能解析成功（待确认下游是否拦截）。

### B. 第三方接口（`CreateTaskController`）

**B1【高｜已核对】防重锁没有 try/finally；插入失败仍返回成功**
- 位置：`(e.g.)CreateTaskController.cs:169-172`、`:234`、`:251-268`、`:271-275`
- 问题：
  - `_processing.ContainsKey` 与 `TryAdd` 分两步，不是原子操作。两个并发请求带同一个 taskId 时可能都通过检查。
  - `_interfaceService.Input(...)` 抛异常时，`TryRemove` 执行不到，taskId 永久留在静态字典里。之后 WMS 重发这个任务，会被 `continue` 静默跳过，并返回 `code=0`。
  - `failure` 不为空（插入失败）时只写日志，最后仍返回 `code=0`，WMS 会认为下发成功。
  - 一批多个任务时，第 N 个校验失败返回 `code=1`，但前 N-1 个已经插入，结果是部分成功。WMS 重发时会因为"已存在"被跳过，表面上看不出问题。
- 结果：任务丢失、两边状态不一致。

**B2【高｜已核对】站台号用字符串子串匹配校验**
- 位置：`:157`、`:204`、`:209`、`:603`
- 写法：`"12101,12106,12201,12206".Contains(task.endNode)`
- 问题：`"1"`、`"21"`、`"06,12"` 这类值都能通过。
  - `submitAgvStatus` 只限制长度不超过 5，于是 `toStation="1"` 会把值写到设备号 1。
  - `toStation="06,12"` 会在 `Convert.ToInt32` 处抛 FormatException，接口返回 500。
- 建议：改为 `HashSet<string>` 精确匹配，站台清单放进配置。

**B3【高｜待确认】入库任务的起点格式可能导致每单 500**
- 位置：`:189-203`
- 问题：`startNode` 少于 6 位时 `startNodeTT=""`，随后 `startNodeTT.Substring(6)` 抛 `ArgumentOutOfRangeException`。
- 如果入库（taskType=1）的起点是 5 位站台号（如 `12101`），每个入库单都会 500。需要确认现场入库报文的实际格式。
- 其他小问题：
  - `Convert.ToInt32(YYCheack)` 遇到非数字会抛异常。
  - 跨区判断用 `>19` 和 `<19`，列号正好是 19 时两侧都能通过。

**B4【中｜已核对】反序列化结果和查询结果没有判空**
- `:416` `ChangePriority`：任务不存在时 `selectTask1` 为 null，`.Value<int>("Status")` 抛空引用。
- `:117`、`:307`、`:361`、`:468`：请求体是 `null` 或类型不对时，`rm` 为 null，后面直接抛空引用。
- `:493`：`Convert.ToInt32(rm.toStation)` 没有保护。
- 以上异常经 ExceptionFilter 返回 500，响应体是英文异常消息，不符合约定的 `{code,msg}` 格式。

**B5【低｜已核对】其他**
- 日志 EventId 用错：`:290`、`:344`、`:652`、`:701` 写的是 `LogInformation(1, ...)`（1 是设备日志），应为接口日志 2。
- `:352` 和 `:660` 的日志文案写成"提升优先级"，实际是取消任务和改站台模式。
- 全部接口共用一个静态 `RateLimiter(100)`，一个接口流量大就会挤占其他接口的额度。

### C. 命令总线、事件总线与工作单元（`RCS.Domain.Seedwork`）

**C1【高｜已核对】通知列表在作用域内一直累积，前一条命令失败会让同作用域里后续命令全部静默回滚**
- 机制：
  - `CommandBus.cs:60` 只有在 `notification.Count == 0` 时才提交，判断的是整个作用域累计的通知数，不是本条命令产生的。
  - `INotification` 注册为 Scoped（`DependencyInjection.cs:21`）。
  - 对照：`WorkUnit.cs:27,40` 用 `before` 记录执行前的数量，是正确写法；CommandBus 没有这样做。
- 已核对的调用点：
  - `RCS.Application.Command/Implements/DeviceService.cs:252-256` `AutoGetManageTask`：循环里没有 `notification.Clear()`，第一条失败后，后面所有 `Next` 命令都会回滚，且没有日志。
  - `DeviceService.cs:212-221`（`GenerateInstruction`）、`:227-236`（`SendInstruction`），以及 `CompleteInstruction`（约 `:283-288`）：`Clear()` 放在 `Execute` 之后。主命令留下的通知会让第一个 `Next` 必定回滚。应在进入循环前先 `Clear()`。
  - `Backgrounds/GalaxisTcpBackground.cs:33-34`：TCP 回调长期共用一个 Scope。`AutoConnectCommandHandler` 和 `AutoConnectFourCommandHandler` 里有 `notification.Clear()`，但 TCP 版没有（`grep` 已核对）。一旦出现一次业务校验失败，这条连接之后的所有命令都不会落库。该处理器属于 Device 领域，请与对应会话的报告交叉核对。
  - `Application.Command` 各服务和 `Domain.Interface` 的 `AsyncInput/AsyncOutputCommandHandler.cs:53-54` 都用 `notification.FirstOrDefault()` 取"本次"失败，实际可能读到前一条命令的残留。
- 影响：调度和任务数据静默不落库，日志里看不到原因。

**C2【高｜已核对】EventBus 消费循环一旦出现异常就永久停止；处理器抛异常时事务仍会提交**
- 位置：`RCS.Domain.Seedwork/EventBus.cs:47-80`
- 问题：
  - 消费循环用 `Task.Factory.StartNew(async ..., LongRunning)` 启动，返回的 `Task<Task>` 没有任何地方观察。
  - `CreateScope`、`GetRequiredService`、`unitOfWork.Enter()`（如数据库连不上）、`unitOfWork.Exit()`（提交失败）都在 try 之外。任何一次异常都会让循环退出，之后所有订阅事件不再处理，宿主也不会察觉。通道是 Unbounded，积压的消息会一直占内存。
  - 每个订阅处理器的异常被 `ContinueWith` 记日志后吞掉。此时 `notification.Count==0`，事务照常提交，失败处理器写了一半的数据会落库。
  - `ReadAllAsync()` 没有传 `stoppingToken`。另外 `LongRunning` 配合 async lambda 没有意义：第一次 await 之后就不在专用线程上了。

**C3【中｜已核对】命令总线把异常层层包装，对外只剩一个 hash**
- 位置：`CommandBus.cs:126`，写法 `throw new Exception($"{hash}", exception)`
- 问题：
  - 嵌套命令每多一层就多包一层。`log` 为 null 时 `hash` 也为 null，消息为空。
  - `ExceptionFilter` 返回的 `context.Exception.Message` 是 hash，不是原因，前端只能看到一串数字。
  - 嵌套分支 `:35-36` 用 `ContinueWith(task => exception = task.Exception)`。处理器被取消时 `task.Exception` 为 null，会被当作成功。

**C4【中｜已核对】死锁重放会把非数据库副作用执行两次**
- 位置：`CommandBus.cs:67-100`
- 问题：除了不可重放的 `WorkUnitCommand`，其他命令遇到死锁都会整条重放。命令里写 PLC、推 SignalR、写 Redis（如 `SecurityRepository.SignAddress` 写黑名单）这类操作，重放时会再做一次，回滚时也不会撤销。
- 建议：给命令加 `Replayable` 标记，默认不重放。

**C5【低｜已核对】事件处理器排序依赖 MediatR 的注册顺序**
- 位置：`Register.cs:27-53`
- 问题：代码从服务集合末尾倒着弹出 `INotificationHandler`，遇到第一个不是 handler 的描述符就停。如果 MediatR 升级后改了注册顺序，`EventHandlerIndex` 排序会静默失效。
- 另外，`EventBus.Subscription` 是静态字典。容器构建两次时（例如集成测试）会重复登记订阅。

### D. 中间件、过滤器与启动

**D1【中｜已核对】ExceptionFilter 把异常原文返回给客户端**
- 位置：`Seedwork/ExceptionFilter.cs:21-26`
- 问题：`Content = context.Exception.Message`，可能包含 SQL 错误、表名、内部 URL（`ErpClient` 的异常里就带完整 URL）。
- 中间件里的异常（黑名单、鉴权阶段访问 Redis 失败）不经过这个过滤器，会变成没有内容的 500。

**D2【中｜已核对】每个请求固定访问 2~3 次 Redis，Redis 不可用时全站 500**
- 位置：`BlacklistMiddleware.cs:21`、`AuthenticationMiddleware.cs:53`、`ActionFilter.cs:53`
- 问题：
  - 每个请求都要查黑名单、校验会话（再加 `AuthenticateSuccessEvent`），并在响应头 `Server-Info` 里写 `safety_value`。
  - Redis 一旦宕机，包括第三方 WMS 在内的所有接口都返回 500，没有降级。
  - `Server-Info` 头会向任何调用方暴露主机名和参数值。

**D3【中｜已核对】ActionFilter 把 HttpContext.Items 全部灌进 Action 参数**
- 位置：`ActionFilter.cs:23-26`
- 问题：会写入 `token`、`ip`、`ua`、`session`，还有 `_ModelCache`（`FromMemberAttribute.cs` 写的）等键。同名的 Action 参数会被覆盖。
- 依赖隐式约定，容易误伤。建议只回填标了 `[FromMiddleware]` 的参数。

**D4【高｜待确认】操作日志很可能把明文密码写进日志表**
- 位置：`ActionFilter.cs:38` 用 `JToken.FromObject(value)` 序列化（Newtonsoft）；`UsersController.cs:250,275` 标注 `[Log(..., Data = ["user"])]`
- 推测过程：
  - `ViewModels/User.cs` 的 `Password` 属性只标了 System.Text.Json 的 `[JsonConverter(typeof(Password))]`，Newtonsoft 不认这个特性。
  - 因此 `Password` 会被当普通对象序列化成 `{Id, Current, Replacement, ...}`。
  - 建用户和改用户时，`Current`（明文密码）会被写进系统日志表。
- 确认方法：建一个用户后查看日志表里该条记录的 `data` 字段。
- 同类问题：
  - `ModifyPasswordCommandHandler.cs:35,41`、`InitializePasswordCommandHandler.cs:35` 把明文密码作为 `AttemptedValue` 放进通知。通知会随 422 响应体返回，也会写进 Debug 日志（`CommandBus.cs:107`）。
  - `NavigateCommandHandler.cs:32,38` 把 token 作为 `AttemptedValue` 放进通知。
  - `Password.ToString()` 返回的就是明文。

**D5【中｜已核对】配置项缺失时启动直接崩溃，或插值静默出错**
- `Startup.cs:64`：`configuration["AllowedOrigins"].Split(';')`，缺这个配置时启动抛空引用。
- `ConfigurationProvider.cs:50-61` 的 `${...}` 插值有三个问题：
  - 两个键互相引用时会无限递归，栈溢出。
  - 引用的键不存在时 `Replace(..., null)` 会把占位符删掉，不报错。
  - 每次取值都 `new Regex(..., RegexOptions.Compiled)`，相当于每次都编译一遍正则，开销很大。
- `StartupFilter.cs:22-28`：启动时用 `.Wait()` 同步等待 Redis 和数据库初始化。`GetService` 返回 null 时会抛空引用，异常被包在 AggregateException 里，不易排查。

**D6【中｜已核对】`appsettings.json` 里有敏感信息和遗留配置（只写位置）**
- `appsettings.json:126`、`:131`：数据库连接串含 `sa` 账号和明文密码，且已提交到 Git。建议改用环境变量或 User Secrets，换成最小权限账号，并轮换这个密码。
- `:120`：Swagger 联系人是个人邮箱。
- `:343-351`：一组外部 LCS 地址是其他项目遗留的，还被 `ErpClient` 引用。
- `:184-211`：`RecurringJobs` 里很多 Job 并未注册，配置和代码不一致。
- 另外，`RCS.Infrastructure.Hangfire/AuthorizationFilter.cs` 里的看板账号密码写死在代码里（只写位置）。

**D7【低｜已核对】Swagger 的 `CustomSchemaIds` 用随机 Guid**
- 位置：`Startup.cs:56`
- 问题：每次启动生成的 schema 名都不同，前端或第三方无法稳定生成客户端代码。

### E. 应用层（Command / Query / Utilities）

**E1【高｜已核对】控制指令列表的时间过滤整段被注释，前端条件被静默忽略**
- 位置：`RCS.Application.Query/Implements/DeviceService.cs:388-398`（`GetControlSchema`），`GetControlHisSchema` 同样（约 `:450-458`）
- 问题：接口签名里有 `beginTimeFrom/To`、`endTimeFrom/To`，实际都没有生效，按时间查询的结果是错的。

**E2【高｜已核对】分页没有上限，也不校验负数**
- 位置：`RCS.Application.Query/ExtensionMethods.cs:43-53` 的 `Page`，以及各个 Controller
- 问题：`limit` 不传就返回全表；可以传 `limit=1000000`；负数直接交给底层处理。日志表、接口记录表、历史表都可能被一次拉空。
- `InterfacesController` 的 Excel 导出也不分页（约 `:62-92`）。

**E3【中｜已核对】日期上界多算一个时刻，各接口写法也不统一**
- 写成 `<= end.AddDays(1)` 的：`Query/Implements/AppService.cs:75,106`，以及 `MessageService.cs`、`InterfaceService.cs` 中的同类写法。会多取到次日 00:00:00 那一刻的记录；`end` 是 `DateTime.MaxValue` 时直接抛异常。
- 写成 `<= end` 的：`Query/DeviceService.cs` 的 `GetErrorSchema`、`GetInstructionSchema`。
- 正确示例：`DailyTaskQuery` 用的是半开区间 `[from, from+1d)`。

**E4【中｜已核对】有失败但接口返回 200**
- 位置：`Application.Command/Implements/DeviceService.cs`，返回 void 的 `Manual*` 方法：
  - `ManualRmsTaskDelete`（约 `:49-57`）
  - `ManualForbiddenSingleVehicles`（约 `:34-41`）
  - `ManualUpdateCellStatus`、`ManualUpdateChargeStation`、`ManualForbiddenVehicles`
- 影响：对应的 Controller（`RmsTaskController.cs:108`、`ForbiddenVehiclesController.cs:72`、`RCSCellController.cs:52`、`ChargeStationController.cs:49`）一律返回 200。命令因通知回滚了，前端仍显示成功。

**E5【中｜已核对】各接口参数未校验导致 500**
- `UsersController.cs:204`：`batch.Data.First().Flag`，Data 为空时抛异常。
- `RolesController.cs:108`、`UtilitiesController.cs:143`：`batch.Data` 为 null。
- `FromMemberAttribute.cs:44-46`：请求体为空或不是 JSON 对象时 `body` 为 null，抛空引用。所有用 `[FromMember]` 的接口都受影响，例如 `ParamsController.SetValue`。
- `RmsIOControlController.cs:96-102`：先用 `valueJ.Value<int>` 再写 `valueJ?.`，判空晚了一步。
- `RmsInstructionController.cs:68`、`RmsIOControlHisController.cs:72`：`Convert.ToInt32` 没有保护。
- `AlarmAnalysisQuery.cs:25`：`FindSystemTimeZoneById` 遇到 Windows 和 IANA 时区名不一致时抛 `TimeZoneNotFoundException`，没有转成业务错误。

**E6【中｜已核对】`RmsIOControlController.ManualCreate` 的字段对应错位**
- 位置：`RmsIOControlController.cs:111-121`
- 问题：
  - `weight` 和 `size` 被当作安迈 ID 和目的地使用。
  - 入参 `device` 只放进了 `jObj`，`Device` 字段实际用的是 `destination`。
  - `Apply` 的返回值被忽略，接口一律返回 201。

**E7【中｜已核对】Hangfire 主循环和后台服务的异常没人观察**
- `Backgrounds/KernelBackground.cs:57-60`：主泵循环只 catch `OperationCanceledException`。`PumpAsync` 抛其他异常时主循环会退出，调度静默停摆（待确认 `PumpAsync` 内部是否已全部兜底）。
- `Seedwork/BackgroundService.cs:58-61`：`ExecuteAsync` 直接返回 `CompletedTask`，内部任务的异常一律被吞，.NET 的 `BackgroundServiceExceptionBehavior` 不起作用。
- `BackgroundService.cs:32-33`：服务没启动过就 `Dispose` 时抛空引用。

**E8【中｜已核对】同步阻塞**
- `Application.Command/Implements/IdentityService.cs:44`：`kickoutHandler.Invoke(e).Wait()`
- `Application.Command/Implements/DeviceService.cs:169`：`broadcastHandler.Invoke(e).Wait()`
- 这两处在 SignalR 推送慢时会阻塞调用线程。`MessageService.cs:31` 已改成异步委托，可以照着改。

### F. 领域层（App / Basic / Identity / Interface / Message）

**F1【高｜已核对】接口事件处理器吞掉所有异常，异步重试没有上限**
- 吞异常：`RCS.Domain.Interface/EventHandlers/*.cs`（约 40 个）统一 `catch (Exception ex) { Notify(..., ex.Message) }`。取消、空引用、解析失败都被当成"调用接口失败"，`ex.Message` 原样写进通知和 `Protocol.Remark`。
- 无限重试：`AsyncInputCommandHandler.cs:40`、`AsyncOutputCommandHandler.cs:40` 的退避公式是 `Executed*(Executed+1)/2`。没有最大次数；`Timeout` 为 0 时永远不放弃。Executed 很大时 int 乘法会溢出。
- 共享通知：`:53-54` 用 `notification.FirstOrDefault()` 判断成败，受 C1 影响。

**F2【中｜已核对】解析与空引用**
- 多个处理器直接 `int.Parse(@event.Unique)`、`Convert.ToInt32(@event.Data)`：`(007)Accept`、`(010)Execute`、`(011)`、`(012)`、`(900)`、`(999)`、`Wcs_IOControlDelete`、`Wms_DeleteIO` 等。
- `SyncOutputExecutingEventHandler_Wms_Apply.cs:34-36`、`:80-87`：`data`、`Parameter` 为空时抛空引用；`Convert.ToInt32(weight)` 可能溢出；`:82` 的判断恒为真，是死判断。

**F3【高｜已核对（源码层面）】默认密码与密码哈希**
- 无盐哈希：`RCS.Infrastructure.Utilities/Sha256Encoding.cs:20` 是不加盐的 SHA-256，并且用 `Encoding.Default`，结果依赖系统代码页，换机器后可能对不上。由 `Domain.Identity/Models/Password.cs` 调用。
- 默认密码可能为空：`UserRepository.cs:277,355` 重置密码时读 Redis 的 `default_password`。参数没加载时值为 null，用户会被置成空串的哈希，或者直接抛异常。默认值是迁移脚本里的 6 位纯数字（不贴原值），可以经 A6 的接口读出来。
- 不强制首次改密：`password_initial` 策略只在前端导航时提示（`NavigateCommandHandler.cs:30-33`），接口层不拦截。

**F4【中｜已核对】Message 与 Basic 领域**
- `RCS.Domain.Message/CommandHandlers/DisconnectCommandHandler.cs:25-26`：`UnregisterConnection` 连续调用了两次，是复制粘贴错误。
- `ConnectCommandHandler` 和 `DisconnectCommandHandler` 校验失败时没有 else，也不 Notify，表现为静默成功。
- `DeleteUserCommandHandler.cs:28-31` 和 `DeleteRoleCommandHandler` 缺少三项校验：
  - 不能删除自己或内置管理员；
  - 角色下还有用户时不能删；
  - Id 不存在时也会按成功处理。

**F5【中｜已核对】Redis 缓存与数据库不一致**
- `SecurityRepository.LoadBlacklist`（`RCS.Infrastructure.Repository/SecurityRepository.cs:23-33`）只往 Redis 写，不删。数据库里解封后，Redis 里的旧记录还在。
- `ParamRepository` 的写法同类：数据库更新后立刻写 Redis，事务回滚时 Redis 不会撤销。

**F6【中｜已核对】`ConfigParamCommandHandler.cs:33` 的正则校验**
- `new Regex(validation).IsMatch(command.Value)`：Value 为 null 时抛 `ArgumentNullException`（命令只校验了 Key）。
- 正则没有设超时，而且每次都新建。

**F7【中｜已核对，范围外】`RCS.Infrastructure.Interface/(e.g.)ErpClient.webapi.cs`**
- `:213,217,419` 用 `ex.Message[..40]` 截取，消息不足 40 个字符时会在 catch 里再抛 `ArgumentOutOfRangeException`，原始错误丢失。
- 每次调用都 `new HttpClient()` 且不释放，有端口耗尽风险。
- URL 配置缺失时会抛异常。
- 完整请求报文和 URL 会写进日志和通知。
- 已转给基础设施会话参考。

### G. 时区

**G1【中｜已核对】时间基准混用**
- 落库和过滤基本都用 `DateTime.Now`（服务器本地时间）：Interface、Message、App、Application.Command、`CrudService`、`RmsIOControlController.cs:121`。
- WebRead、报警分析、日报按 `RCS_TASK_TIME_ZONE`（`appsettings.json:5`）换算。`BusinessFlowQuery.cs:25` 直接用 `UtcNow`。`AlarmRecordsQuery.cs:20-21` 里，内核数据按 UTC，历史数据按本地墙钟。
- 风险：服务器所在时区和 `RCS_TASK_TIME_ZONE` 不一致时，同一个业务日在不同页面统计结果不同。
- `DailyTaskQuery.cs:16` 直接读环境变量 `RGV_MODE`，绕开了配置系统。
- 建议：引入 `IClock`（或 .NET 8 的 `TimeProvider`），统一约定"存储用 UTC、展示按站点时区"。

---

## 二、优化、简化与解耦

### 低风险，可立即做

| # | 做法 | 收益 | 风险 |
|---|---|---|---|
| L1 | `CommandBus.Execute` 的顶层分支记录执行前的 `notification.Count`，提交条件改为"本次没有新增通知"（与 `WorkUnit` 相同写法）。各 `Next` 循环在每条命令前 `Clear()`。 | 一次性修好 C1 和 F1 的连锁回滚 | 低。需要回归：原本依赖"前一条失败、后一条跟着回滚"的流程，若有，要单独处理 |
| L2 | 抽一个 `Page(offset, limit)` 规范方法：offset 取 `Max(0, …)`，limit 设默认值，上限 1000；再加一个 `WhereDateRange(start, end)` 半开区间扩展。Query 层统一调用。 | 修 E2、E3，并删掉十几处重复代码 | 低。前端如果依赖"不传 limit 就返回全部"，要同步改 |
| L3 | Controller 里重复的 `if (offset\|\|limit) {count} else {items.Count()}` 抽成 `ToPagedResult` 扩展，或让 Query 服务直接返回 `(items, total)`。涉及 Roles、RmsTask、Instructions、Devices、Logs 等十多个 Controller。 | 去重，统一响应结构 | 低 |
| L4 | 黑名单 IP 只从连接地址取；需要经过反向代理时，改用 `ForwardedHeadersMiddleware` 并配置 `KnownProxies`。 | 修 A3 | 低 |
| L5 | `ExceptionFilter` 对外只返回通用信息加 traceId，原文只写日志。CommandBus 抛出前先解开包装。 | 修 D1、C3 | 低 |
| L6 | `CreateTaskController` 改四处：站台改用 `HashSet` 精确匹配；防重锁改成 `TryAdd` 判断返回值，并放进 try/finally；`failure` 不为空时返回 `code=1`；入参判空。 | 修 B1、B2、B4 | 低到中。需要与 WMS 联调回归 |
| L7 | `ActionFilter` 的日志序列化时排除 Password 字段（或给 `User.Password` 加 Newtonsoft 的 `[JsonIgnore]`）；改密的 Notify 不再传明文。 | 修 D4 | 低 |
| L8 | `ParamsController.GetValue` 用 `Ok(value)` 返回，并加可读键白名单，至少排除 `default_password` 这类键。 | 修 A6 | 低 |
| L9 | `DisconnectCommandHandler.cs:26` 删除重复的那一行。 | 修 F4 | 极低 |
| L10 | `ErpClient` 的 `ex.Message[..40]` 改为安全截断；`HttpClient` 改由 `IHttpClientFactory` 提供。 | 修 F7 | 低 |
| L11 | 删除死代码：<br>• `Startup.cs:77-114` 被注释的 18 个 `Host<SiemensPlcVehicalN>` 和 `RecurringJobs` 注释块<br>• `RmsTaskController.cs:144-168` 等文件末尾的整段注释<br>• Query `DeviceService` 里被注释的过滤（先确认 E1 是否该恢复）<br>• `Application.Utilities` 的通用 CRUD：`AutoMapper.cs` 里没有配置任何映射，`api/{resource}` 实际不可用，而且会把所有不存在的 `api/xxx` 路径都变成 500 而不是 404 | 降低阅读成本，减少误路由 | 低。CRUD 若要保留，需加资源白名单 |
| L12 | `ConfigurationProvider` 的正则改为 `static readonly`，并加防循环引用（深度限制）；`AllowedOrigins` 缺失时给默认值或启动时明确报错。 | 修 D5 | 低 |
| L13 | 去掉 `Server-Info` 响应头，或改成只返回版本号。 | 减少每个请求的 Redis 访问，避免信息泄露 | 低。先确认前端是否在用 `safety_value`（待确认） |
| L14 | `appsettings.json` 里的连接串移到环境变量或 `appsettings.{Environment}.json`（加入 `.gitignore`）；删除其他项目遗留的外部地址。 | 修 D6 | 低。部署脚本要同步改 |
| L15 | 文件名和命名清理：去掉文件名里的 `(e.g.)` 前缀（这些是生产代码）；目录 `pubic` 改为 `Public`；方法名 `cheackBarcodeRemark`、`stationModeUpdate` 等改为统一风格。 | 可读性 | 低。改名会影响 Git 历史追溯 |

### 需要较大重构

| # | 做法 | 收益 | 风险 |
|---|---|---|---|
| H1 | **接口级授权**：加一个 `[Permission("菜单URL")]` 特性，在 AuthenticationMiddleware 里取会话权限做校验（复用 `ISessionRepository.HasPermission`）。先覆盖用户、角色、参数、内核、指令强制完成这几类危险接口，再推广到全部。 | 修 A1，是本报告最关键的一项 | 中到高。要整理菜单 URL 与 API 的对应关系，权限配错会挡住现场操作，建议先只记日志、观察一段时间再拦截 |
| H2 | **第三方接口鉴权**：给 `api/wcs/thirdParty/*` 加 IP 白名单（配置化）和共享密钥签名；写 PLC 的两个接口额外校验站台清单。 | 修 A2 | 中。需要和 WMS 厂商协商 |
| H3 | **EventBus 重写消费循环**：`ExecuteAsync` 直接 `await` 消费循环；每条消息独立 try/catch，异常不让循环退出；处理器失败时整条回滚，并记入死信表；`ReadAllAsync(stoppingToken)`。 | 修 C2 | 中。改变了"部分成功也提交"的现有语义，要回归各订阅方 |
| H4 | **统一 BackgroundService 基类**：把真实的 `ExecuteAsync` Task 交给宿主；内部统一 try/catch，记日志，退避后重启；`KernelBackground` 主循环加兜底。18 个 `SiemensPlcVehicalNBackground` 合并成一个参数化类，由配置驱动注册。 | 修 E7，大幅去重 | 中 |
| H5 | **拆分过胖接口**：<br>• `Application.Command.IDeviceService`（约 29 个方法）按职责拆成连接、指令 Job、人工操作、设备控制 4 个接口<br>• `Application.Query.IDeviceService` 拆成设备、指令、控制、路线、车辆 5 个接口，十几个参数的长参数列表改为过滤对象<br>• `IWmsClient`（约 40 个方法）按用例拆分，返回强类型 DTO 而不是 `JObject` | 降低耦合，方便测试 | 中。改动面大，可以逐个接口迁移 |
| H6 | **业务逻辑下沉**：<br>• `CreateTaskController`：700 多行，包括校验、坐标换算、跨区规则，迁到 `Domain.Interface` 的命令或校验器里<br>• `RmsIOControlController.ManualCreate`、`DevicesController.ManualCreate`（switch 字符串）、`InterfacesController.Export`（Excel 生成）、`RmsInstructionController.GetInstructionTask` 迁到应用服务<br>• Controller 直接依赖 `Domain.Shared.IDeviceService`（绕过应用层和工作单元，直接写 PLC），改为经应用服务调用 | Controller 变薄，规则可以单测 | 中 |
| H7 | **统一执行与失败返回模式**：在应用层封装 `Task<Failure> Run(ICommand)`，执行前记录通知基线，返回本次失败；所有 `Manual*` 方法都返回 Failure，由 Controller 映射成 422。 | 修 E4，消除三十多处 `notification.FirstOrDefault()` 的复制粘贴 | 中 |
| H8 | **Domain.Interface 的事件分发**：现在约 45 个处理器各自用 `if (Scope==… && Function==…)` 过滤，每个事件都要遍历全部处理器。改为按 `(scope, function)` 建字典直接找到处理器；四个 Sync/Async 命令处理器抽一个公共基类；异步重试加最大次数和死信。 | 修 F1，性能更好，结构更清晰 | 中 |
| H9 | **领域层与 Newtonsoft、JObject 解耦**：`Domain.Shared` 的接口（如 `GetInstructions` 返回 `JObject`）改为返回 DTO；`Domain.*` 只依赖抽象，不依赖 `Infrastructure.Utilities`，把 JsonHelper、Sha256 等搬到 Seedwork 或 Shared。Query 层直接用 Dapper 和 `Infrastructure.Database` 在读模型侧可以接受，但 `Application.Query` 引用 `Domain.Kernel` 的原因要确认。 | 依赖方向正确，便于替换序列化或存储 | 中到高 |
| H10 | **密码体系升级**：用 PBKDF2 或 BCrypt 加盐哈希，登录时兼容旧哈希并在成功后自动升级；后端强制首次改密；默认密码不再可以经接口读出；把账号冻结判断移到密码校验之前。 | 修 F3、A5 | 中。要做数据迁移和兼容 |
| H11 | **统一时钟与时区**：注入 `TimeProvider`，存储一律 UTC，按 `RCS_TASK_TIME_ZONE` 展示；时区名统一用 IANA，Windows 上做映射。 | 修 G1、E5 时区部分 | 高。涉及历史数据和全部报表 |
| H12 | **死锁重放语义**：给命令加 `Replayable` 标记，默认不重放；有外部副作用的命令显式声明不可重放。 | 修 C4 | 中 |

---

## 三、优先改动清单（前 10 条）

按"影响 × 修复成本"排序：

1. **C1/L1 通知残留导致静默回滚**：改 `CommandBus.cs:60` 的提交条件，并给 `DeviceService` 的 `AutoGetManageTask`、`GenerateInstruction`、`SendInstruction`、`CompleteInstruction` 循环补 `Clear()`；同时核对 `GalaxisTcpBackground` 的长生命周期 Scope。改动小，直接影响调度数据会不会丢。
2. **B1/B2/L6 第三方任务接口**：防重锁加 try/finally，失败时如实返回 `code=1`，站台改为精确匹配，并确认 B3 入库起点格式。直接关系到 WMS 任务丢失和误写 PLC。
3. **A1/H1 接口级授权**：先给用户、角色、参数、内核启停、强制完成指令、禁用车辆这几类危险接口加权限校验。
4. **C2/H3 EventBus 消费循环兜底**：至少给循环体加 try/catch，保证循环不会退出；处理器失败时不提交。
5. **E7 后台循环兜底**：`KernelBackground` 主泵循环和 `BackgroundService` 基类加异常捕获和日志，避免调度静默停摆。
6. **A2/A3/L4/H2 网络边界**：黑名单不再信任 `X-Real-IP` 和 `X-Forwarded-For`；第三方接口加 IP 白名单。
7. **D4/L7 + A6/L8 敏感信息**：确认并修复操作日志里的明文密码；`api/params` 不再返回 `default_password`；改密失败的通知不再带明文。
8. **D6/L14 配置里的 sa 明文密码**：移出仓库，换最小权限账号并轮换密码；删除遗留的外部地址。
9. **E1 + E2/L2 查询正确性与分页上限**：确认是否恢复控制指令的时间过滤；统一分页上限和日期半开区间。
10. **D1/C3/L5 统一错误出口**：对外隐藏异常原文，返回 traceId；命令总线抛出前解开包装，前端能拿到可读的原因。

---

## 附：与其他审查会话的交叉点

- Device 领域：`AutoConnectTcpCommandHandler` 缺 `notification.Clear()`，与 C1 相关。
- Kernel 领域：`KernelBackground` 主泵、`PumpAsync` 内部是否已兜底，与 E7 相关。
- 基础设施：`RCS.Infrastructure.Interface/(e.g.)ErpClient.webapi.cs`（F7）、`SecurityRepository` 和 `ParamRepository` 的缓存一致性（F5）、`RCS.Infrastructure.Hangfire/AuthorizationFilter.cs` 写死的看板账号（D6）。
