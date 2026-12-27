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
        /// <summary>业务行还在、还没写过开始时间</summary>
        Task<bool> IsNotStartedAsync(long taskNo);
        /// <summary>条件写开始时间（仅 start_time 为空时写入），返回是否首次写入</summary>
        Task<bool> TryMarkStartedAsync(long taskNo, DateTime startTime);
        Task<CellBroadcastHint> UpdateCellsForPickupAsync(BusinessTask task);
        Task<CellBroadcastHint> UpdateCellsForDropoffAsync(BusinessTask task);
        /// <summary>只改普通货位的有货状态（人工取 / 放货）；货位不存在时抛异常</summary>
        Task<CellBroadcastHint> SetCellLoadedAsync(string cellCode, bool loaded);
        Task CompleteTaskAndAdvanceInstructionsAsync(BusinessTask task);
        /// <summary>任务所在的指令组还没结束，取消时要通知 WMS；已由人工删除 / 完成指令处理掉的不用</summary>
        Task<bool> HasOpenGroupAsync(BusinessTask task);
        /// <summary>取消任务：归档后删行，并删除还没结束的指令组</summary>
        Task CancelTaskRecordsAsync(BusinessTask task);
        /// <summary>IO_CONTROL 里四向车还没做完的单（状态小于 12）</summary>
        Task<List<OpenControl>> GetOpenControlsAsync();
        Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items);
        /// <summary>改终点：rms_tasks 的终点格、巷道、层</summary>
        Task ChangeEndAsync(BusinessTask task, string endCell);
        /// <summary>改终点：IO_CONTROL 的终点</summary>
        Task ChangeControlEndAsync(BusinessTask task, string endCell);
    }
}
