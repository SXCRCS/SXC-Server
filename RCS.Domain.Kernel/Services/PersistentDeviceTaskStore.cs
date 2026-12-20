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
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 设备任务存储的领域服务实现（IDeviceTaskStore + IMapBoundStore）：
    /// 计算 command_payload_json 与 payload_hash、换算多层坐标仓储经后台工作单元构造注入（事务走 CommandBus）。Scoped：一次内核会话一个实例。
    /// </summary>
    public sealed class PersistentDeviceTaskStore(
        IBackgroundWorkUnit<IKernelRuntimeRepository, IDeviceTaskRepository> uow,   // 写权围栏与台账在同一事务
        PersistentKernelStore writer,                                               // 本会话的内核存储（持有写权令牌）
        KernelOptions options
    ) : IDeviceTaskStore, IMapBoundStore
    {
        private readonly string _site = options.SiteId;

        public SiteMap? Map { get; private set; }

        /// <summary>shk：绑定本会话的地图，只能绑一次；旧会话迟到的写仍按旧地图换算，不借用新会话的地图【TCP车辆链路补齐方案 T7】</summary>
        public void Bind(SiteMap map, long buildId, long configVersion)
        {
            if (Map != null) throw new InvalidOperationException("设备任务台账已绑定过会话，不能重复绑定");
            Map = map;
        }

        // ==================== 写权 ====================

        // shk：写权令牌跟本会话的内核存储走（令牌在内核恢复时才取到，所以写的时候现比）；与写入放在同一事务里比对，纯读不围栏。
        // shk：作用逻辑：内核重启后旧网关 / 执行器迟到的写按旧会话的令牌被库里的新令牌拒绝【TCP车辆链路补齐方案 T7】
        public Task SaveAsync(DeviceTask t) => uow.Execute(async (runtime, repo) =>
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
                await repo.UpdateAsync(new DeviceTaskModel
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
                    job_id = existing.job_id,
                    started_at_utc = existing.started_at_utc ?? (t.Status == DeviceTaskStatus.Accepted ? now : null),
                    finished_at_utc = t.FinishedUtc,
                    version = existing.version + 1,
                    updated_at_utc = now,
                }).ConfigureAwait(false);
            }
            else
            {
                long wireSeq = await repo.NextWireCommandSeqAsync().ConfigureAwait(false);
                await repo.InsertAsync(new DeviceTaskModel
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
                    job_id = await repo.GetActiveJobIdAsync(_site, t.RmsId).ConfigureAwait(false),
                    finished_at_utc = t.FinishedUtc,
                    version = 1,
                    updated_at_utc = now,
                }).ConfigureAwait(false);
            }
        });

        public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) =>
            uow.Execute<IReadOnlyList<DeviceTask>>(async (_, repo) =>
            {
                var rows = await repo.GetByVehicleAsync(_site, rmsId).ConfigureAwait(false);
                return rows.Select(FromRow).ToList();
            });

        public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() =>
            uow.Execute<IReadOnlyList<DeviceTask>>(async (_, repo) =>
            {
                var rows = await repo.GetActiveAsync(_site).ConfigureAwait(false);
                return rows.Select(FromRow).ToList();
            });

        public Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId) =>
            uow.Execute<IReadOnlyList<DeviceTask>>(async (_, repo) =>
            {
                var rows = await repo.GetByJobAsync(_site, jobId, 20).ConfigureAwait(false);
                return rows.Select(FromRow).ToList();
            });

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
}
