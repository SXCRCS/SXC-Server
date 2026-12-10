using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Repositories
{
    /// <summary>业务任务表持久化仓储接口（仅含数据库读写操作，不夹带 WMS/WebSocket 推送副作用）</summary>
    public interface IBusinessTaskRepository
    {
        Task<List<BusinessTask>> ScanTasksAsync();
        Task<bool> TryBindJobAsync(long taskNo, string jobId, DateTime updateTime);
        Task UpdateProgressIfChangedAsync(long taskNo, int status, int rmsId, DateTime updateTime);
        /// <summary>【TCP车辆链路补齐方案 §6】条件写开始时间（仅 start_time 为空时写入），返回是否首次写入</summary>
        Task<bool> TryMarkStartedAsync(long taskNo, DateTime startTime);
        Task<CellBroadcastHint> UpdateCellsForPickupAsync(BusinessTask task);
        Task<CellBroadcastHint> UpdateCellsForDropoffAsync(BusinessTask task);
        Task CompleteTaskAndAdvanceInstructionsAsync(BusinessTask task);
        Task CancelTaskRecordsAsync(BusinessTask task);
    }
}
