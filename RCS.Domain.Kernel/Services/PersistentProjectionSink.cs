using Microsoft.Extensions.DependencyInjection;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 内核车况投影输出服务（IKernelProjectionSink）：
/// 展开占用行并经 Seedwork 后台工作单元（IBackgroundWorkUnit → CommandBus） 提交到 IKernelProjectionRepository，提交后容错向前端推送车况。
/// </summary>
public sealed class PersistentProjectionSink(IBackgroundWorkUnit uow, IServiceScopeFactory? scopes = null) : IKernelProjectionSink
{
    public async Task<ProjectionWriteResult> WriteAsync(ProjectionBatch batch)
    {
        var occupancyRows = new List<VehicleOccupancyRowModel>();
        if (batch.WriteOccupancy)
        {
            var now = DateTime.UtcNow;
            foreach (var v in batch.Vehicles)
            {
                foreach (var o in v.Occupied.Distinct())
                {
                    occupancyRows.Add(new VehicleOccupancyRowModel
                    {
                        SiteId = batch.SiteId,
                        BuildId = batch.BuildId,
                        Layer = o.Layer,
                        CellIdx = o.Local,
                        OwnerRms = v.RmsId,
                        Source = "exec",
                        SourceRef = v.SourceRef,
                        SourceVersion = batch.SourceVersion,
                        ProjectedAtUtc = now,
                    });
                }
            }
        }

        var result = await uow.Execute(
            sp => sp.GetRequiredService<IKernelProjectionRepository>().SaveProjectionBatchAsync(batch, occupancyRows))
            .ConfigureAwait(false);

        if (scopes != null)
        {
            try
            {
                using var scope = scopes.CreateScope();
                if (scope.ServiceProvider.GetService<IKernelFrontendNotifier>() is { } notifier)
                {
                    foreach (var v in batch.Vehicles)
                    {
                        try
                        {
                            await notifier.BroadcastVehicleStateAsync(v.RmsId, v.Loaded ? 1 : 0, v.FrontState, 0, v.TaskNo).ConfigureAwait(false);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        return result;
    }
}
