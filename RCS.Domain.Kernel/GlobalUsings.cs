// shk：内核各子命名空间统一引入——搬迁时只改了每个文件的 namespace 行、删掉 using Scheduling.*，
// shk：原来互相引用的类型靠这里一次性可见，正文不用逐个补 using【迁移方案§2.3.3】
global using Kean.Domain.Kernel.Adapters;
global using Kean.Domain.Kernel.Connections;
global using Kean.Domain.Kernel.Enums;
global using Kean.Domain.Kernel.Models;
global using Kean.Domain.Kernel.Repositories;
global using Kean.Domain.Kernel.Runtime;
global using Kean.Domain.Kernel.Services;
global using Kean.Domain.Kernel.Strategies;
global using Kean.Domain.Kernel.Strategies.Dispatch;
global using Kean.Domain.Kernel.Strategies.Execution;
global using Kean.Domain.Kernel.Strategies.Rules;
global using Kean.Domain.Kernel.Strategies.Snapshot;
global using Kean.Domain.Kernel.Strategies.Trial;
