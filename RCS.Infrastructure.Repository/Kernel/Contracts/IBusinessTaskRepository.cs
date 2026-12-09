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
namespace Kean.Infrastructure.Repository.Kernel;

/// <summary>业务任务表持久化仓储接口（仅含数据库读写操作，不夹带 WMS/WebSocket 推送副作用）</summary>
public interface IBusinessTaskRepository
{
    Task<List<BusinessTask>> ScanTasksAsync();
    Task<bool> TryBindJobAsync(long taskNo, string jobId, DateTime updateTime);
    Task UpdateProgressIfChangedAsync(long taskNo, int status, int rmsId, DateTime updateTime);
    Task<CellBroadcastHint> UpdateCellsForPickupAsync(BusinessTask task);
    Task<CellBroadcastHint> UpdateCellsForDropoffAsync(BusinessTask task);
    Task CompleteTaskAndAdvanceInstructionsAsync(BusinessTask task);
    Task CancelTaskRecordsAsync(BusinessTask task);
}
