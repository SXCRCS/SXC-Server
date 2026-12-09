#nullable enable
using Kean.Infrastructure.Database.Repository.Default.Entities;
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

/// <summary>设备任务持久化仓储接口（对应 device_task）</summary>
public interface IDeviceTaskRepository
{
    Task<int?> GetRouteStepLayerAsync(string siteId, string routeId, int step);
    Task<device_task?> GetForUpdateAsync(long taskId);
    Task<long> NextWireCommandSeqAsync();
    Task InsertAsync(device_task model);
    Task UpdateAsync(device_task model);
    Task<List<device_task>> GetByVehicleAsync(string siteId, int rmsId);
    Task<List<device_task>> GetActiveAsync(string siteId);
    Task ClearBySiteAsync(string siteId);
}
