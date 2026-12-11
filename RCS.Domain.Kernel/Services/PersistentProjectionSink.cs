using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using Microsoft.Extensions.Logging;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 内核车况投影输出服务（IKernelProjectionSink）：
    /// 展开占用行并提交到构造注入的 IKernelProjectionRepository（事务走 CommandBus），提交后容错向前端推送车况。
    /// </summary>
    public sealed class PersistentProjectionSink(
        IBackgroundWorkUnit<IKernelProjectionRepository> uow,   // 投影仓储
        IKernelFrontendNotifier notifier,                       // 前端推送
        ILogger<PersistentProjectionSink>? logger = null
    ) : IKernelProjectionSink
    {
        public async Task<ProjectionWriteResult> WriteAsync(ProjectionBatch batch)
        {
            var occupancyRows = new List<VehicleOccupancyModel>();
            if (batch.WriteOccupancy)
            {
                var now = DateTime.UtcNow;
                foreach (var v in batch.Vehicles)
                {
                    foreach (var o in v.Occupied.Distinct())
                    {
                        occupancyRows.Add(new VehicleOccupancyModel
                        {
                            site_id = batch.SiteId,
                            build_id = batch.BuildId,
                            layer = o.Layer,
                            cell_idx = o.Local,
                            owner_rms = v.RmsId,
                            source = "exec",
                            source_ref = v.SourceRef,
                            source_version = batch.SourceVersion,
                            projected_at_utc = now,
                        });
                    }
                }
            }

            var result = await uow.Execute(repo => repo.SaveProjectionBatchAsync(batch, occupancyRows))
                .ConfigureAwait(false);

            await FrontendBroadcast.TryNotifyAsync(notifier, logger, "车况投影", async target =>
            {
                foreach (var v in batch.Vehicles)
                {
                    // 单车推送失败不影响其余车
                    try
                    {
                        await target.BroadcastVehicleStateAsync(v.RmsId, v.Loaded ? 1 : 0, v.FrontState, v.FaultCode, v.TaskNo).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning(ex, "内核前端推送失败（车{RmsId} 车况），不影响已提交的落库", v.RmsId);
                    }
                }
            }).ConfigureAwait(false);

            return result;
        }
    }
}
