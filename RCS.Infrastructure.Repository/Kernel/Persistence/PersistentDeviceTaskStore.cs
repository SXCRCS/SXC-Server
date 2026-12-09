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
using System.Security.Cryptography;
using System.Text.Json;
using static Kean.Infrastructure.Repository.Kernel.KernelPersistenceConverter;

namespace Kean.Infrastructure.Repository.Kernel;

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
            await repo.UpdateAsync(new device_task
            {
                task_id = t.TaskId,
                site_id = existing.site_id,
                rms_id = t.RmsId,
                route_id = t.RouteId,
                seq = t.Seq,
                kind = t.Kind.ToString(),
                from_step = t.FromStep,
                to_step = t.ToStep,
                from_layer = fl,
                from_cell_idx = fromLocal,
                to_layer = tl,
                to_cell_idx = toLocal,
                axis = (byte)t.Axis,
                state = t.Status.ToString(),
                active = t.IsActive,
                wire_command_id = existing.wire_command_id,
                command_payload_json = payload,
                payload_hash = hash,
                adapter_generation = existing.adapter_generation,
                created_at_utc = existing.created_at_utc,
                finished_at_utc = t.FinishedUtc,
                version = existing.version + 1,
                updated_at_utc = now,
            }).ConfigureAwait(false);
        }
        else
        {
            long wireSeq = await repo.NextWireCommandSeqAsync().ConfigureAwait(false);
            await repo.InsertAsync(new device_task
            {
                task_id = t.TaskId,
                site_id = _site,
                rms_id = t.RmsId,
                route_id = t.RouteId,
                seq = t.Seq,
                kind = t.Kind.ToString(),
                from_step = t.FromStep,
                to_step = t.ToStep,
                from_layer = fl,
                from_cell_idx = fromLocal,
                to_layer = tl,
                to_cell_idx = toLocal,
                axis = (byte)t.Axis,
                state = t.Status.ToString(),
                active = t.IsActive,
                wire_command_id = wireSeq.ToString(),
                command_payload_json = payload,
                payload_hash = hash,
                adapter_generation = 0,
                created_at_utc = t.CreatedUtc,
                finished_at_utc = t.FinishedUtc,
                version = 1,
                updated_at_utc = now,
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

    private DeviceTask FromRow(device_task x)
    {
        int? wire = null;
        string? frame = null;
        if (!string.IsNullOrEmpty(x.command_payload_json))
        {
            using var doc = JsonDocument.Parse(x.command_payload_json);
            if (doc.RootElement.TryGetProperty("WireTaskNo", out var w) && w.ValueKind == JsonValueKind.Number) wire = w.GetInt32();
            if (doc.RootElement.TryGetProperty("Frame", out var f) && f.ValueKind == JsonValueKind.String) frame = f.GetString();
        }
        return new DeviceTask(
            x.task_id,
            x.rms_id,
            x.route_id,
            x.seq,
            Parse<DeviceTaskKind>(x.kind),
            x.from_step,
            x.to_step,
            Map?.GlobalOf(x.from_layer, x.from_cell_idx) ?? x.from_cell_idx,
            Map?.GlobalOf(x.to_layer, x.to_cell_idx) ?? x.to_cell_idx,
            (TravelAxis)x.axis,
            Parse<DeviceTaskStatus>(x.state),
            Utc(x.created_at_utc),
            Utc(x.finished_at_utc),
            wire,
            frame);
    }
}
