using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Text.Json;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 设备任务存储的领域服务实现（IDeviceTaskStore + IMapBoundStore）：
/// 计算 command_payload_json 与 payload_hash、换算多层坐标并经 Seedwork 后台工作单元（IBackgroundWorkUnit → CommandBus） 调用 IDeviceTaskRepository。
/// </summary>
public sealed class PersistentDeviceTaskStore(IBackgroundWorkUnit uow, KernelOptions options) : IDeviceTaskStore, IMapBoundStore
{
    private readonly string _site = options.SiteId;

    public SiteMap? Map { get; set; }

    public void BindMap(SiteMap map, long buildId, long configVersion) => Map = map;

    public Task SaveAsync(DeviceTask t) => uow.Execute(async sp =>
    {
        var repo = sp.GetRequiredService<IDeviceTaskRepository>();
        var now = DateTime.UtcNow;
        string payload = JsonSerializer.Serialize(new
        {
            t.TaskId,
            t.RmsId,
            t.RouteId,
            t.Seq,
            Kind = t.Kind.ToString(),
            t.FromStep,
            t.ToStep,
            t.FromCell,
            t.ToCell,
            Axis = t.Axis.ToString(),
            t.WireTaskNo,
            Frame = t.Payload,
        });
        byte[] hash = t.Payload is { Length: > 0 } hex ? SHA256.HashData(Convert.FromHexString(hex)) : Sha256(payload);

        int fl;
        int tl;
        if (Map != null)
        {
            fl = Map.LayerOf(t.FromCell);
            tl = Map.LayerOf(t.ToCell);
        }
        else
        {
            fl = await repo.GetRouteStepLayerAsync(_site, t.RouteId, t.FromStep).ConfigureAwait(false) ?? 0;
            tl = await repo.GetRouteStepLayerAsync(_site, t.RouteId, t.ToStep).ConfigureAwait(false) ?? fl;
        }

        int fromLocal = Map?.LocalOf(t.FromCell) ?? t.FromCell;
        int toLocal = Map?.LocalOf(t.ToCell) ?? t.ToCell;

        var existing = await repo.GetForUpdateAsync(t.TaskId).ConfigureAwait(false);
        if (existing != null)
        {
            await repo.UpdateAsync(new DeviceTaskRowModel
            {
                TaskId = t.TaskId,
                SiteId = existing.SiteId,
                RmsId = t.RmsId,
                RouteId = t.RouteId,
                Seq = t.Seq,
                Kind = t.Kind.ToString(),
                FromStep = t.FromStep,
                ToStep = t.ToStep,
                FromLayer = fl,
                FromCellIdx = fromLocal,
                ToLayer = tl,
                ToCellIdx = toLocal,
                Axis = (byte)t.Axis,
                State = t.Status.ToString(),
                Active = t.IsActive,
                WireCommandId = existing.WireCommandId,
                CommandPayloadJson = payload,
                PayloadHash = hash,
                AdapterGeneration = existing.AdapterGeneration,
                CreatedAtUtc = existing.CreatedAtUtc,
                FinishedAtUtc = t.FinishedUtc,
                Version = existing.Version + 1,
                UpdatedAtUtc = now,
            }).ConfigureAwait(false);
        }
        else
        {
            long wireSeq = await repo.NextWireCommandSeqAsync().ConfigureAwait(false);
            await repo.InsertAsync(new DeviceTaskRowModel
            {
                TaskId = t.TaskId,
                SiteId = _site,
                RmsId = t.RmsId,
                RouteId = t.RouteId,
                Seq = t.Seq,
                Kind = t.Kind.ToString(),
                FromStep = t.FromStep,
                ToStep = t.ToStep,
                FromLayer = fl,
                FromCellIdx = fromLocal,
                ToLayer = tl,
                ToCellIdx = toLocal,
                Axis = (byte)t.Axis,
                State = t.Status.ToString(),
                Active = t.IsActive,
                WireCommandId = wireSeq.ToString(),
                CommandPayloadJson = payload,
                PayloadHash = hash,
                AdapterGeneration = 0,
                CreatedAtUtc = t.CreatedUtc,
                FinishedAtUtc = t.FinishedUtc,
                Version = 1,
                UpdatedAtUtc = now,
            }).ConfigureAwait(false);
        }
    });

    public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) =>
        uow.Execute<IReadOnlyList<DeviceTask>>(async sp =>
        {
            var rows = await sp.GetRequiredService<IDeviceTaskRepository>().GetByVehicleAsync(_site, rmsId).ConfigureAwait(false);
            return rows.Select(FromRow).ToList();
        });

    public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() =>
        uow.Execute<IReadOnlyList<DeviceTask>>(async sp =>
        {
            var rows = await sp.GetRequiredService<IDeviceTaskRepository>().GetActiveAsync(_site).ConfigureAwait(false);
            return rows.Select(FromRow).ToList();
        });

    public Task ClearAsync() =>
        uow.Execute(sp => sp.GetRequiredService<IDeviceTaskRepository>().ClearBySiteAsync(_site));

    private DeviceTask FromRow(DeviceTaskRowModel x)
    {
        int? wire = null;
        string? frame = null;
        if (!string.IsNullOrEmpty(x.CommandPayloadJson))
        {
            using var doc = JsonDocument.Parse(x.CommandPayloadJson);
            if (doc.RootElement.TryGetProperty("WireTaskNo", out var w) && w.ValueKind == JsonValueKind.Number) wire = w.GetInt32();
            if (doc.RootElement.TryGetProperty("Frame", out var f) && f.ValueKind == JsonValueKind.String) frame = f.GetString();
        }
        return new DeviceTask(
            x.TaskId,
            x.RmsId,
            x.RouteId,
            x.Seq,
            Parse<DeviceTaskKind>(x.Kind),
            x.FromStep,
            x.ToStep,
            Map?.GlobalOf(x.FromLayer, x.FromCellIdx) ?? x.FromCellIdx,
            Map?.GlobalOf(x.ToLayer, x.ToCellIdx) ?? x.ToCellIdx,
            (TravelAxis)x.Axis,
            Parse<DeviceTaskStatus>(x.State),
            Utc(x.CreatedAtUtc),
            Utc(x.FinishedAtUtc),
            wire,
            frame);
    }
}
