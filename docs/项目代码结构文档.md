# RCS (StandCodeSXC) 项目代码结构文档

## 1. 项目概述

RCS（机器人控制系统）是一个基于 **.NET 8.0** 的企业级仓储控制管理系统，采用 **DDD（领域驱动设计）+ CQRS（命令查询职责分离）+ 事件驱动** 架构模式。项目命名空间为 `Kean`，解决方案包含 **22 个子项目**，分为四个主要层次。

---

## 2. 整体架构

```
┌──────────────────────────────────────────────────────────┐
│                 Presentation 层 (表现层)                   │
│              RCS.Presentation.Rest (主入口)                │
│         REST API / SignalR Hubs / Background Jobs         │
├──────────────────────────────────────────────────────────┤
│                 Application 层 (应用层)                     │
│   RCS.Application.Command  │  RCS.Application.Query      │
│   RCS.Application.Utilities                                 │
├──────────────────────────────────────────────────────────┤
│                   Domain 层 (领域层)                        │
│  RCS.Domain.Seedwork (基石)  │  RCS.Domain.Shared (共享)  │
│  RCS.Domain.App              │  RCS.Domain.Basic          │
│  RCS.Domain.Device           │  RCS.Domain.Identity       │
│  RCS.Domain.Interface        │  RCS.Domain.Message        │
├──────────────────────────────────────────────────────────┤
│               Infrastructure 层 (基础设施层)                │
│  RCS.Infrastructure.Connection  │  RCS.Infrastructure.Database │
│  RCS.Infrastructure.Repository  │  RCS.Infrastructure.NoSql    │
│  RCS.Infrastructure.Network     │  RCS.Infrastructure.Hangfire │
│  RCS.Infrastructure.SignalR     │  RCS.Infrastructure.Soap     │
│  RCS.Infrastructure.Interface   │  RCS.Infrastructure.Utilities│
└──────────────────────────────────────────────────────────┘
```

---

## 3. 技术栈

| 类别 | 技术/库 | 版本 |
|------|---------|------|
| 目标框架 | .NET 8.0 | - |
| CQRS/中介者 | MediatR | 12.4.1 |
| 数据验证 | FluentValidation | 11.11.0 |
| 对象映射 | AutoMapper | 13.0.1 |
| 数据访问 | Dapper | 2.1.35 |
| 数据库迁移 | FluentMigrator | 6.2.0 |
| SQL Server | Microsoft.Data.SqlClient | 5.2.2 |
| MySQL | MySql.Data | 9.1.0 |
| Oracle | Oracle.ManagedDataAccess.Core | 23.6.1 |
| PostgreSQL | Npgsql | 9.0.1 |
| 缓存/NoSQL | StackExchange.Redis | 2.8.16 |
| MQTT 消息 | MQTTnet | 4.3.7.1207 |
| OPC UA | OPCFoundation.NetStandard.Opc.Ua | 1.5.374.126 |
| 任务调度 | Hangfire + Redis | 1.8.15 |
| 实时通信 | ASP.NET Core SignalR | - |
| 日志 | Serilog + Elastic Sink | 8.0.3 |
| API 文档 | Swashbuckle (Swagger) | 7.1.0 |
| Excel 处理 | EPPlus | 7.5.1 |
| SOAP 服务 | SoapCore | 1.1.0.51 |
| JSON | Newtonsoft.Json | 13.0.3 |

---

## 4. 项目模块详解

### 4.1 Presentation 层（表现层）

#### `RCS.Presentation.Rest` — REST API 主入口

应用的主入口项目，暴露 REST API、SignalR Hubs，管理后台任务和定时作业。

| 目录 | 说明 | 文件数 |
|------|------|--------|
| `Controllers/` | REST API 控制器 | 18 个 |
| `Controllers/pubic/` | 公共控制器（任务创建等） | 2 个 |
| `Hubs/` | SignalR 实时通信 Hub | 3 个 |
| `Backgrounds/` | 后台服务（PLC 连接轮询） | 20 个 |
| `Jobs/` | Hangfire 定时任务 | 20 个 |
| `Seedwork/` | 框架基础设施（中间件、过滤器等） | 18 个 |

**主要 Controller：**

| 控制器 | 职责 |
|--------|------|
| `UsersController` | 用户管理 |
| `RolesController` | 角色管理 |
| `SessionsController` | 会话/登录管理 |
| `DevicesController` | 设备管理 |
| `InstructionsController` | 指令管理 |
| `InterfacesController` | 外部接口管理 |
| `LogsController` | 日志查询 |
| `ParamsController` | 参数配置 |
| `ChargeStationController` | 充电站管理 |
| `VehiclesController` | 车辆管理 |
| `ForbiddenVehiclesController` | 禁行车辆管理 |
| `RCSCellController` | RCS 单元格管理 |
| `RmsTaskController` | RMS 任务管理 |
| `RmsIOControlController` | RMS IO 控制 |
| `RmsInstructionController` | RMS 指令管理 |
| `RmsDeviceRouteController` | RMS 设备路由 |
| `UtilitiesController` | 工具/通用功能 |

**SignalR Hubs：**

| Hub | 职责 |
|-----|------|
| `IdentityHub` | 身份信息实时推送 |
| `MessageHub` | 消息实时推送 |
| `MonitorHub` | 设备监控实时推送 |

**启动流程（Program.cs → Startup.cs）：**

```
Program.Main()
  → CreateHostBuilder()
    → Host.CreateDefaultBuilder()
    → ConfigureAppConfiguration (自定义配置源)
    → UseStartup<Startup>()
    → UseSerilog (结构化日志)
  → Build()
  → Run()

Startup.ConfigureServices()
  → 注册 Swagger / CORS / Background / Hangfire / SignalR / Controllers
  → 按顺序调用各模块 DependencyInjection

Startup.Configure()
  → UseHangfire → UseSwagger → UseRouting
  → UseCors → UseBlacklist → UseAuthentication
  → UseEndpoints (MapControllers + MapHubs)
```

---

### 4.2 Application 层（应用层）

实现 CQRS 模式，分离命令（写操作）和查询（读操作）。

#### `RCS.Application.Command` — 命令服务

| 目录 | 说明 |
|------|------|
| `Interfaces/` | 命令服务接口定义（6 个） |
| `Implements/` | 命令服务实现（6 个） |
| `ViewModels/` | 命令视图模型（6 个） |

注册的应用服务：`IAppService`、`IBasicService`、`IDeviceService`、`IIdentityService`、`IInterfaceService`、`IMessageService`

#### `RCS.Application.Query` — 查询服务

| 目录 | 说明 |
|------|------|
| `Interfaces/` | 查询服务接口定义（6 个） |
| `Implements/` | 查询服务实现（6 个） |
| `ViewModels/` | 查询视图模型（19 个） |

直接依赖 `Infrastructure.Database` 和 `Infrastructure.NoSql` 进行数据读取。

#### `RCS.Application.Utilities` — 应用工具服务

提供跨域的通用应用服务功能。

---

### 4.3 Domain 层（领域层）

核心业务逻辑层，包含命令、事件、处理器、模型和仓储接口。

#### `RCS.Domain.Seedwork` — 领域基石

提供整个领域层的基础设施基类和接口，是所有 Domain 项目的公共依赖。

| 核心类/接口 | 说明 |
|------------|------|
| `Entity<T>` | 实体基类，实现泛型 ID 和相等比较 |
| `ValueObject` | 值对象基类 |
| `ICommand` | 命令接口，继承 `MediatR.IRequest` |
| `ICommandHandler` | 命令处理器接口 |
| `IEvent` | 事件接口，继承 `MediatR.INotification` |
| `IEventHandler` | 事件处理器接口 |
| `IEventBus` | 事件总线接口 |
| `ICommandBus` | 命令总线接口 |
| `IUnitOfWork` | 工作单元接口（事务管理） |
| `ISubscription` | 事件订阅接口 |
| `INotification` | 通知接口 |
| `CommandBus` | 命令总线实现（基于 MediatR，管理工作单元和事务） |
| `EventBus` | 事件总线实现（基于 Channel 的异步事件处理，继承 BackgroundService） |
| `CommandValidator` | 命令验证器 |
| `CommandLogger` | 命令日志记录器 |
| `BatchCommand` / `BatchCommandHandler` | 批量命令支持 |

**命令处理流程：**
```
Controller → Application.Command.Service
  → CommandBus.Send(command)
    → MediatR → CommandHandler
      → IUnitOfWork.Enter() (开启事务)
      → Repository 操作
      → EventBus.Publish() (发布事件)
      → IUnitOfWork.Exit() (提交/回滚)
```

**事件处理流程：**
```
EventBus.Publish(topic, payload)
  → Channel.Writer (写入通道)
  → BackgroundService 消费
    → 查找 Subscription 订阅
    → 创建 Scope
    → IUnitOfWork.Enter()
    → 顺次执行订阅处理器
    → 根据 INotification 决定提交或回滚
```

#### `RCS.Domain.Shared` — 领域共享接口

定义跨域的共享服务接口，被各业务域实现。

| 接口 | 说明 |
|------|------|
| `IAppService` | 应用域共享服务（获取参数） |
| `IDeviceService` | 设备域共享服务 |
| `IIdentityService` | 身份域共享服务 |
| `IInterfaceService` | 接口域共享服务 |
| `IMessageService` | 消息域共享服务（发送消息） |

#### `RCS.Domain.App` — 应用域

| 目录 | 文件数 | 说明 |
|------|--------|------|
| `Commands/` | 4 | 应用域命令定义 |
| `CommandHandlers/` | 4 | 命令处理器 |
| `Repositories/` | 3 | 仓储接口 |

通过 `SharedService` 实现 `IAppService` 共享接口。

#### `RCS.Domain.Basic` — 基础域

管理基础数据（用户、角色、字典等）。

| 目录 | 文件数 | 说明 |
|------|--------|------|
| `Commands/` | 8 | 基础域命令 |
| `CommandHandlers/` | 8 | 命令处理器 |
| `Events/` | 8 | 领域事件 |
| `EventHandlers/` | 3 | 事件处理器 |
| `Models/` | 2 | 领域模型 |
| `Repositories/` | 2 | 仓储接口 |

#### `RCS.Domain.Device` — 设备域（最复杂的业务域）

管理设备控制、PLC 通信、车辆调度等核心业务。

| 目录 | 文件数 | 说明 |
|------|--------|------|
| `Commands/` | 43 | 设备域命令 |
| `CommandHandlers/` | 43 | 命令处理器 |
| `Connections/` | 22 | PLC/Socket 连接接口 |
| `Drivers/` | 15+1 | 设备驱动程序 |
| `Enums/` | 8 | 枚举定义 |
| `Events/` | 8 | 领域事件 |
| `EventHandlers/` | 19 | 事件处理器 |
| `Models/` | 15 | 领域模型 |
| `Repositories/` | 12 | 仓储接口 |
| `States/` | 11 | 设备状态机 |
| `Strategies/` | 3 | 策略模式实现 |
| `Subscriptions/` | 2 | 事件订阅 |
| `DeviceModel/` | 2 | 设备模型定义 |
| `algorithmKUn/` | 9 | 路径算法（K-Un） |

#### `RCS.Domain.Identity` — 身份认证域

管理用户认证、授权、会话等。

| 目录 | 文件数 | 说明 |
|------|--------|------|
| `Commands/` | 10 | 身份域命令 |
| `CommandHandlers/` | 10 | 命令处理器 |
| `Connections/` | 1 | Socket 连接接口 |
| `Enums/` | 2 | 枚举定义 |
| `Events/` | 8 | 领域事件 |
| `EventHandlers/` | 11 | 事件处理器 |
| `Models/` | 3 | 领域模型 |
| `Repositories/` | 3 | 仓储接口 |

#### `RCS.Domain.Interface` — 接口域

管理与外部系统（WMS、ERP 等）的集成接口。

| 目录 | 文件数 | 说明 |
|------|--------|------|
| `Commands/` | 4 | 接口域命令 |
| `CommandHandlers/` | 4 | 命令处理器 |
| `Enums/` | 1 | 枚举定义 |
| `Events/` | 8 | 领域事件 |
| `EventHandlers/` | 46 | 事件处理器（最多） |
| `Models/` | 1 | 领域模型 |
| `RemoteClients/` | 2 | 远程客户端接口 |
| `Repositories/` | 1 | 仓储接口 |
| `Subscriptions/` | 1 | 事件订阅 |

#### `RCS.Domain.Message` — 消息域

管理系统内消息通知。

| 目录 | 文件数 | 说明 |
|------|--------|------|
| `Commands/` | 5 | 消息域命令 |
| `CommandHandlers/` | 5 | 命令处理器 |
| `Connections/` | 1 | Socket 连接接口 |
| `Events/` | 1 | 领域事件 |
| `EventHandlers/` | 1 | 事件处理器 |
| `Repositories/` | 1 | 仓储接口 |

---

### 4.4 Infrastructure 层（基础设施层）

#### `RCS.Infrastructure.Connection` — 连接管理

管理 PLC 和 Socket 物理连接。

| 连接类 | 说明 |
|--------|------|
| `IdentitySocketConnection` | 身份域 Socket 连接 |
| `MessageSocketConnection` | 消息域 Socket 连接 |
| `MonitorSocketConnection` | 设备监控 Socket 连接 |
| `SiemensPlcConnection` | 西门子 PLC 主连接 |
| `SiemensPlcVehical1~18Connection` | 西门子 PLC 车辆连接（18 条） |

所有连接注册为 **Singleton** 生命周期。

#### `RCS.Infrastructure.Database` — 数据访问层

| 目录 | 说明 |
|------|------|
| `Seedwork/` | 数据库基础框架（30 个文件，含连接工厂、迁移基类等） |
| `Repository/` | 数据库仓库实现（5+2 个文件） |

支持多数据库：SQL Server、MySQL、Oracle、PostgreSQL，通过 Dapper 进行数据访问，FluentMigrator 进行迁移管理。

#### `RCS.Infrastructure.Repository` — 仓储实现

实现各域定义的仓储接口，统一管理数据操作。

主要仓库：`CellCommonRepository`、`DeviceRepository`、`DictDataRepRepository`、`InstructionRepository`、`InterfaceRepository`、`LogRepository`、`MessageRepository`、`ParamRepository` 等（14+ 个）。

依赖所有 Domain 项目和 `Infrastructure.Database`、`Infrastructure.NoSql`。

#### `RCS.Infrastructure.NoSql` — NoSQL 存储

| 目录 | 说明 |
|------|------|
| `Redis/` | Redis 操作封装（13 个文件） |
| `Repository/` | NoSQL 仓库实现 |

使用 StackExchange.Redis 客户端。

#### `RCS.Infrastructure.Network` — 网络通信

| 类 | 说明 |
|----|------|
| `MqttClient` | MQTT 客户端 |
| `OpcUaClient` | OPC UA 客户端 |
| `TcpClient` / `TcpServer` | TCP 通信 |
| `UdpGroup` / `UdpPeer` | UDP 通信 |
| `Heartbeat` | 心跳检测 |

#### `RCS.Infrastructure.Hangfire` — 任务调度

基于 Hangfire + Redis 的后台任务调度框架。

| 类 | 说明 |
|----|------|
| `HangfireConfiguration` | Hangfire 配置 |
| `RecurringJobBuilder` | 循环任务构建器 |
| `RecurringJobCollection` | 循环任务集合 |
| `IRecurringJob` | 循环任务接口 |
| `DisallowConcurrentExecutionAttribute` | 禁止并发执行特性 |
| `ExpirationTimeoutAttribute` | 过期超时特性 |

#### `RCS.Infrastructure.SignalR` — 实时通信

提供 SignalR Hub 的封装，支持 WebSocket 实时推送。

#### `RCS.Infrastructure.Soap` — SOAP Web 服务

基于 SoapCore 提供 SOAP 协议支持，用于对接传统企业系统。

#### `RCS.Infrastructure.Interface` — 外部系统集成

| 目录 | 说明 |
|------|------|
| `Wms/` | WMS 仓储管理系统客户端 |

提供与 WMS/ERP 等外部系统的集成接口。

#### `RCS.Infrastructure.Utilities` — 通用工具库

提供配置读取、JSON 处理等通用工具功能。

---

## 5. 服务注册顺序

在 `Startup.cs` 中，依赖注入按以下顺序注册：

```csharp
// 1. Infrastructure 层
Infrastructure.Connection.DependencyInjection    // 物理连接
Infrastructure.Database.DependencyInjection      // 数据库连接
Infrastructure.Interface.DependencyInjection     // 外部接口
Infrastructure.NoSql.DependencyInjection         // Redis
Infrastructure.Repository.DependencyInjection   // 仓储实现

// 2. Domain 层
Domain.Seedwork.DependencyInjection            // 基石（MediatR、EventBus、CommandBus）
Domain.App.DependencyInjection                 // 应用域
Domain.Basic.DependencyInjection               // 基础域
Domain.Device.DependencyInjection               // 设备域
Domain.Identity.DependencyInjection             // 身份域
Domain.Interface.DependencyInjection            // 接口域
Domain.Message.DependencyInjection              // 消息域

// 3. Application 层
Application.Command.DependencyInjection          // 命令服务
Application.Query.DependencyInjection            // 查询服务
Application.Utilities.DependencyInjection        // 工具服务
```

---

## 6. 项目依赖关系图

```
RCS.Presentation.Rest (主入口)
├── RCS.Application.Command
│   ├── RCS.Domain.Seedwork
│   ├── RCS.Domain.Shared
│   └── (各 Domain 项目间接引用)
├── RCS.Application.Query
│   ├── RCS.Infrastructure.Database
│   ├── RCS.Infrastructure.NoSql
│   └── RCS.Infrastructure.Utilities
├── RCS.Application.Utilities
├── RCS.Infrastructure.Connection
│   ├── RCS.Domain.Identity (连接接口)
│   ├── RCS.Domain.Message (连接接口)
│   └── RCS.Domain.Device (连接接口)
├── RCS.Infrastructure.Database
│   └── (多数据库驱动)
├── RCS.Infrastructure.Repository
│   ├── 所有 Domain 项目
│   ├── RCS.Infrastructure.Database
│   ├── RCS.Infrastructure.NoSql
│   └── RCS.Infrastructure.Utilities
├── RCS.Infrastructure.Hangfire
├── RCS.Infrastructure.SignalR
├── RCS.Infrastructure.Interface
│   ├── 各 Domain 项目
│   ├── RCS.Infrastructure.Database
│   ├── RCS.Infrastructure.Network
│   ├── RCS.Infrastructure.NoSql
│   ├── RCS.Infrastructure.Soap
│   └── RCS.Infrastructure.Utilities
└── 各 Domain 项目
    ├── RCS.Domain.Seedwork (公共基石)
    ├── RCS.Domain.Shared (共享接口)
    └── RCS.Infrastructure.Utilities
```

---

## 7. 核心设计模式

| 模式 | 实现 | 说明 |
|------|------|------|
| **CQRS** | CommandBus + MediatR | 命令/查询分离，命令通过 CommandBus 发送 |
| **事件驱动** | EventBus + Channel | 基于 Channel 的异步事件发布/订阅 |
| **工作单元** | IUnitOfWork | 管理事务边界（Enter/Exit/Catch） |
| **仓储模式** | Repository | 数据访问抽象，Domain 定义接口，Infrastructure 实现 |
| **依赖注入** | 各模块 DependencyInjection | 每个模块独立的 DI 注册类 |
| **策略模式** | Strategies/ | 设备域策略选择 |
| **状态机** | States/ | 设备状态管理 |
| **后台服务** | BackgroundService + Hangfire | PLC 轮询 + 定时任务 |

---

## 8. 请求处理完整链路

```
HTTP 请求
  → ASP.NET Core 中间件管道
    → Hangfire Dashboard (如果是 /hangfire)
    → Swagger (如果是 /swagger)
    → CORS 处理
    → 黑名单检查
    → 身份认证
    → 路由匹配 → Controller
      → Application.Command/Query.Service
        → CommandBus.Send(ICommand) 或 直接数据库查询
          → MediatR → CommandHandler.Handle()
            → IUnitOfWork.Enter() 开启事务
            → Repository 数据操作
            → EventBus.Publish() 发布事件
            → IUnitOfWork.Exit() 提交事务
          → 返回结果
        → 返回 ViewModel
      → HTTP 响应
```

---

## 9. 定时任务一览（Hangfire Jobs）

| Job 类 | 说明 |
|--------|------|
| `InstructionGenerateJob` | 指令生成 |
| `AutoGetManageTaskJob` | 自动获取管理任务 |
| `AutoCheckOtherRouteTaskJob` | 检查其他路径任务 |
| `AutoChangeLayerTaskJob` | 自动换层任务 |
| `AutoBatteyTaskJob` | 自动电池任务 |
| `AutoFinishInstructionTaskJob` | 自动完成指令任务 |
| `AutoFinishRmsTaskJob` | 自动完成 RMS 任务 |
| `AutoDealSelectRmsTaskJob` | 自动处理选择 RMS 任务 |
| `RmsUpToGetGoodsTaskJob` | RMS 取货任务 |
| `AutoCheckDeathLockJob` | 死锁检测 |
| `RmsTaskScheduleJob` | RMS 任务调度 |
| `RmsInstructionsScheduleJob` | RMS 指令调度 |
| `InstructionSendJob` | 指令发送 |
| `InstructionCompleteJob` | 指令完成 |
| `AutoEmptyApplyTaskJob` | 空申请任务 |
| `AutoSafeDoorJob` | 安全门控制 |
| `WcsApplyJob` | WCS 申请 |
| `WcsReportStatus` | WCS 状态上报 |
| `InFirstMyAmJob` | 首次入库任务 |
| `WcsTaskWriteGate` | WCS 任务写闸 |

---

*文档生成时间：2025年9月*
*项目：StandCodeSXC — 新加坡镁光 RCS 仓储控制系统*
