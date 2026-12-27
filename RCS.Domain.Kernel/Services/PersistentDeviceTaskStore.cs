using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 设备任务台账：每次状态变化写一行，写之前先核对写权令牌。一次内核会话一个实例。
    /// </summary>
    public sealed class PersistentDeviceTaskStore(
        IBackgroundWorkUnit<IKernelRuntimeRepository, IDeviceTaskRepository> uow,   // 写权围栏与台账在同一事务
        PersistentKernelStore writer,                                               // 本会话的内核存储（持有写权令牌）
        KernelOptions options
    ) : IDeviceTaskStore
    {
        private readonly string _site = options.SiteId;

        public SiteMap? Map { get; private set; }

        /// <summary>绑定本会话的地图，只能绑一次；旧会话迟到的写仍按旧地图换算</summary>
        public void Bind(SiteMap map)
        {
            if (Map != null) throw new InvalidOperationException("设备任务台账已绑定过会话，不能重复绑定");
            Map = map;
        }

        // ==================== 写权 ====================

        // 令牌要和写入在同一个事务里核对：内核重启后，旧会话迟到的写会被库里的新令牌拒绝。只读不核对
        // 开连接是同步的，整个放到线程池，不卡调用的线程
        public Task SaveAsync(DeviceTask t) => Task.Run(() => uow.Execute(async (runtime, repo) =>
        {
            await writer.CheckFence(runtime).ConfigureAwait(false);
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

            int fromLayer = Map?.LayerOf(t.FromCell) ?? await repo.GetRouteStepLayerAsync(_site, t.RouteId, t.FromStep).ConfigureAwait(false) ?? 0;
            int toLayer = Map?.LayerOf(t.ToCell) ?? await repo.GetRouteStepLayerAsync(_site, t.RouteId, t.ToStep).ConfigureAwait(false) ?? fromLayer;

            var old = await repo.GetForUpdateAsync(t.TaskId).ConfigureAwait(false);
            var row = new DeviceTaskModel
            {
                task_id = t.TaskId,
                site_id = _site,
                rms_id = t.RmsId,
                route_id = t.RouteId,
                seq = t.Seq,
                kind = t.Kind.ToString(),
                from_step = t.FromStep,
                to_step = t.ToStep,
                from_layer = fromLayer,
                from_cell_idx = Map.Local(t.FromCell),
                to_layer = toLayer,
                to_cell_idx = Map.Local(t.ToCell),
                axis = (byte)t.Axis,
                state = t.Status.ToString(),
                active = t.IsActive,
                command_payload_json = payload,
                payload_hash = hash,
                created_at_utc = t.CreatedUtc,
                finished_at_utc = t.FinishedUtc,
                version = 1,
                updated_at_utc = now,
            };
            if (old == null)
            {
                row.wire_command_id = (await repo.NextWireCommandSeqAsync().ConfigureAwait(false)).ToString();
                row.job_id = await repo.GetActiveJobIdAsync(_site, t.RmsId).ConfigureAwait(false);
                await repo.InsertAsync(row).ConfigureAwait(false);
                return;
            }
            // 建行时定下的几列不变
            row.site_id = old.site_id;
            row.wire_command_id = old.wire_command_id;
            row.adapter_generation = old.adapter_generation;
            row.created_at_utc = old.created_at_utc;
            row.job_id = old.job_id;
            row.started_at_utc = old.started_at_utc ?? (t.Status == DeviceTaskStatus.Accepted ? now : null);
            row.version = old.version + 1;
            await repo.UpdateAsync(row).ConfigureAwait(false);
        }));

        public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) => LoadAsync(repo => repo.GetByVehicleAsync(_site, rmsId));

        public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() => LoadAsync(repo => repo.GetActiveAsync(_site));

        public Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId) => LoadAsync(repo => repo.GetByJobAsync(_site, jobId, 20));

        private Task<IReadOnlyList<DeviceTask>> LoadAsync(Func<IDeviceTaskRepository, Task<List<DeviceTaskModel>>> read) =>
            Task.Run(() => uow.Execute<IReadOnlyList<DeviceTask>>(async (_, repo) => (await read(repo).ConfigureAwait(false)).Select(FromRow).ToList()));

        public Task ClearAsync() =>
            uow.Execute(async (runtime, repo) =>
            {
                await writer.CheckFence(runtime).ConfigureAwait(false);
                await repo.ClearBySiteAsync(_site).ConfigureAwait(false);
            });

        private DeviceTask FromRow(DeviceTaskModel x)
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
                Map.Global(x.from_layer, x.from_cell_idx),
                Map.Global(x.to_layer, x.to_cell_idx),
                (TravelAxis)x.axis,
                Parse<DeviceTaskStatus>(x.state),
                Utc(x.created_at_utc),
                Utc(x.finished_at_utc),
                wire,
                frame);
        }
    }
}
