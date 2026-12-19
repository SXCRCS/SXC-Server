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
        Task ClearBySiteAsync(string siteId);
    }
}
