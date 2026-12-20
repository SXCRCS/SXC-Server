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
        /// <summary>单事务批量条件绑定作业号（仅 job_id 为空的行写入），返回实际绑定成功的 TaskNo 集合</summary>
        Task<HashSet<long>> BindJobsBatchAsync(IReadOnlyList<(long TaskNo, string JobId)> items, DateTime updateTime);
        Task UpdateProgressIfChangedAsync(long taskNo, int status, int rmsId, DateTime updateTime);
        /// <summary>单事务批量进度回写（仅状态或车号实际变化的行更新，消除逐行 SELECT + N+1 事务）</summary>
        Task UpdateProgressBatchAsync(IReadOnlyList<(long TaskNo, int Status, int RmsId)> items, DateTime updateTime);
        /// <summary>【TCP车辆链路补齐方案 §6】条件写开始时间（仅 start_time 为空时写入），返回是否首次写入</summary>
        Task<bool> TryMarkStartedAsync(long taskNo, DateTime startTime);
        Task<CellBroadcastHint> UpdateCellsForPickupAsync(BusinessTask task);
        Task<CellBroadcastHint> UpdateCellsForDropoffAsync(BusinessTask task);
        /// <summary>只改普通货位的有货状态（人工取 / 放货）；货位不存在时抛异常</summary>
        Task<CellBroadcastHint> SetCellLoadedAsync(string cellCode, bool loaded);
        Task CompleteTaskAndAdvanceInstructionsAsync(BusinessTask task);
        /// <summary>取消任务：归档后删行，并删除还没结束的指令组；返回是否删了指令组（删了才要通知 WMS 取消）</summary>
        Task<bool> CancelTaskRecordsAsync(BusinessTask task);
        /// <summary>IO_CONTROL 里四向车还没做完的单（状态小于 12）</summary>
        Task<List<OpenControl>> GetOpenControlsAsync();
        Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items);
        /// <summary>改终点：rms_tasks 的终点格、巷道、层和 IO_CONTROL 的终点一起改</summary>
        Task ChangeEndAsync(BusinessTask task, string endCell);
    }
}
