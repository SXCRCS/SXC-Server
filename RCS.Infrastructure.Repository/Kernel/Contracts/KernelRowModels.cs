#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain;
using Kean.Domain.Shared;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;

using Kean.Infrastructure.Database.Repository.Default.Entities;

namespace Kean.Infrastructure.Repository.Kernel;

// 内核持久化辅助类型。2026-12-09 合并两层映射后行模型已删除，持久化直接使用 Infrastructure.Database 的实体（改名对照见 outputs/ddd-evaluation/mapping-table.tsv）

/// <summary>重启一致读返回的原始表行聚合</summary>
public sealed record KernelRawSnapshotData(
    IReadOnlyList<vehicle_runtime> Vehicles,
    IReadOnlyList<route> Routes,
    IReadOnlyList<route_step> Steps,
    IReadOnlyList<vehicle_intent> Intents,
    IReadOnlyList<lease> Leases);

/// <summary>取/放货后返回给领域层的前端货位状态广播提示（事务提交后由领域层推送）</summary>
public sealed record CellBroadcastHint(bool ShouldBroadcast, string CellCode, int Loaded);
