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
    /// <summary>设备任务持久化仓储接口（对应 device_task）</summary>
    public interface IDeviceTaskRepository
    {
        Task<int?> GetRouteStepLayerAsync(string siteId, string routeId, int step);
        Task<DeviceTaskModel?> GetForUpdateAsync(long taskId);
        Task<long> NextWireCommandSeqAsync();
        /// <summary>车当前认领的作业号（没有为空）</summary>
        Task<string?> GetActiveJobIdAsync(string siteId, int rmsId);
        Task InsertAsync(DeviceTaskModel model);
        Task UpdateAsync(DeviceTaskModel model);
        Task<List<DeviceTaskModel>> GetByVehicleAsync(string siteId, int rmsId);
        Task<List<DeviceTaskModel>> GetActiveAsync(string siteId);
        /// <summary>作业最近的设备任务，实时表和历史表都查，按 task_id 从新到旧，最多 limit 条</summary>
        Task<List<DeviceTaskModel>> GetByJobAsync(string siteId, string jobId, int limit);
        Task ClearBySiteAsync(string siteId);
        /// <summary>把已结束且最后更新早于 updatedBeforeUtc 的设备任务迁入 device_task_his（按 task_id 升序，一次至多 batch 条），返回迁移条数</summary>
        Task<int> ArchiveFinishedAsync(DateTime updatedBeforeUtc, int batch);
    }
}
