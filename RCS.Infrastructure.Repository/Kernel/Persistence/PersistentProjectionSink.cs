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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Kean.Infrastructure.Repository.Kernel;

/// <summary>
/// 内核车况投影输出服务（IKernelProjectionSink）：
/// 展开占用行并经 Seedwork 后台工作单元（IBackgroundWorkUnit → CommandBus） 提交到 IKernelProjectionRepository，提交后容错向前端推送车况。
/// </summary>
public sealed class PersistentProjectionSink(IBackgroundWorkUnit uow, IServiceScopeFactory? scopes = null, ILogger<PersistentProjectionSink>? logger = null) : IKernelProjectionSink
{
    public async Task<ProjectionWriteResult> WriteAsync(ProjectionBatch batch)
    {
        var occupancyRows = new List<vehicle_occupancy>();
        if (batch.WriteOccupancy)
        {
            var now = DateTime.UtcNow;
            foreach (var v in batch.Vehicles)
            {
                foreach (var o in v.Occupied.Distinct())
                {
                    occupancyRows.Add(new vehicle_occupancy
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

        var result = await uow.Execute(
            sp => sp.GetRequiredService<IKernelProjectionRepository>().SaveProjectionBatchAsync(batch, occupancyRows))
            .ConfigureAwait(false);

        await FrontendBroadcast.TryNotifyAsync(scopes, logger, "车况投影", async notifier =>
        {
            foreach (var v in batch.Vehicles)
            {
                // 单车推送失败不影响其余车
                try
                {
                    await notifier.BroadcastVehicleStateAsync(v.RmsId, v.Loaded ? 1 : 0, v.FrontState, 0, v.TaskNo).ConfigureAwait(false);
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
