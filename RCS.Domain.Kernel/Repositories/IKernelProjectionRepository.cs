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
    /// <summary>内核车况投影持久化仓储接口（对应 rms_vehicles / WCS_CELL 锁格 / vehicle_occupancy）</summary>
    public interface IKernelProjectionRepository
    {
        Task<ProjectionWriteResult> SaveProjectionBatchAsync(ProjectionBatch batch, IReadOnlyList<VehicleOccupancyModel> occupancyRows);
    }
}
