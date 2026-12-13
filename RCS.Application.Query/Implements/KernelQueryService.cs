using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 调度内核只读查询服务实现（直连 DefaultDb 只读表）
    /// </summary>
    public sealed class KernelQueryService(IDefaultDb database) : IKernelQueryService
    {
        public async Task<KernelSiteRuntimeView> GetSiteRuntime(string siteId)
        {
            var schema = database.From<site_runtime>();
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            var row = (await schema.Select()).FirstOrDefault();
            if (row == null) return null;
            return new KernelSiteRuntimeView
            {
                SiteId = row.site_id,
                WriterInstanceId = row.writer_instance_id,
                FencingToken = row.fencing_token,
                WriterHeartbeatUtc = DateTime.SpecifyKind(row.writer_heartbeat_utc, DateTimeKind.Utc),
                Paused = row.paused,
                PauseReason = row.pause_reason,
                RunState = row.run_state,
                BuildId = row.build_id,
                ConfigVersion = row.config_version,
                Version = row.version,
                UpdatedAtUtc = DateTime.SpecifyKind(row.updated_at_utc, DateTimeKind.Utc),
            };
        }

        public async Task<IEnumerable<KernelVehicleView>> GetVehicles(string siteId, int? rmsId = null)
        {
            var schema = database.From<vehicle_runtime>();
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            if (rmsId.HasValue) schema = schema.Where(x => x.rms_id == rmsId.Value);
            var rows = await schema.Select();
            return rows.OrderBy(x => x.rms_id).Select(r => new KernelVehicleView
            {
                SiteId = r.site_id,
                RmsId = r.rms_id,
                ModelId = r.model_id,
                VehicleState = r.vehicle_state,
                VehicleLife = r.vehicle_life,
                Online = r.online,
                LoadState = r.load_state,
                LastLayer = r.last_layer,
                LastCellIdx = r.last_cell_idx,
                CurrentRouteId = r.current_route_id,
                ConfirmedStep = r.confirmed_step,
                GrantedStep = r.granted_step,
                RouteStatus = r.route_status,
                JobId = r.job_id,
                Version = r.version,
                UpdatedAtUtc = DateTime.SpecifyKind(r.updated_at_utc, DateTimeKind.Utc),
            }).ToList();
        }

        public async Task<KernelRouteView> GetCurrentRoute(string siteId, int rmsId)
        {
            var vehicles = await database.From<vehicle_runtime>()
                .Where(x => x.rms_id == rmsId)
                .Select();
            var vehicle = vehicles.FirstOrDefault(x => string.IsNullOrWhiteSpace(siteId) || x.site_id == siteId);
            if (vehicle?.current_route_id is null) return null;

            var actualSite = string.IsNullOrWhiteSpace(siteId) ? vehicle.site_id : siteId;
            var routes = await database.From<route>()
                .Where(x => x.site_id == actualSite && x.route_id == vehicle.current_route_id)
                .Select();
            var current = routes.FirstOrDefault();
            if (current == null) return null;

            var steps = await database.From<route_step>()
                .Where(x => x.site_id == actualSite && x.route_id == current.route_id)
                .Select();
            var cells = await database.From<cell>()
                .Where(x => x.site_id == actualSite && x.build_id == current.build_id)
                .Select();
            var byIndex = cells.ToDictionary(x => (x.layer, x.cell_idx));

            var ordered = steps.OrderBy(x => x.step).ToList();
            var views = ordered.Select(x =>
            {
                byIndex.TryGetValue((x.layer, x.cell_idx), out var position);
                return new KernelRouteStepView
                {
                    Step = x.step,
                    Layer = x.layer,
                    CellIdx = x.cell_idx,
                    CellCode = position?.cell_code,
                    X = position?.x ?? 0,
                    Y = position?.y ?? 0,
                    MoveKind = x.move_kind,
                    LegalStop = x.legal_stop,
                    StopAtEnd = x.stop_at_end,
                };
            }).ToList();

            return new KernelRouteView
            {
                SiteId = actualSite,
                RmsId = vehicle.rms_id,
                RouteId = current.route_id,
                JobId = current.job_id,
                Purpose = current.purpose,
                RouteStatus = vehicle.route_status,
                LastStep = current.last_step,
                ConfirmedStep = vehicle.confirmed_step,
                GrantedStep = vehicle.granted_step,
                Steps = views,
            };
        }

        public async Task<IEnumerable<KernelJobView>> GetJobs(string siteId, bool activeOnly = true, int? limit = 200)
        {
            var schema = database.From<kernel_job>();
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            if (activeOnly) schema = schema.Where(x => x.active == true);
            var rows = await schema.Select();
            var ordered = rows.OrderByDescending(x => x.updated_at_utc);
            var sliced = limit is > 0 ? ordered.Take(limit.Value) : ordered;
            return sliced.Select(r => new KernelJobView
            {
                SiteId = r.site_id,
                JobId = r.job_id,
                Kind = r.kind,
                Status = r.status,
                Active = r.active,
                Priority = r.priority,
                PickupLayer = r.pickup_layer,
                PickupCellIdx = r.pickup_cell_idx,
                DropoffLayer = r.dropoff_layer,
                DropoffCellIdx = r.dropoff_cell_idx,
                Segment = r.segment,
                ClaimedBy = r.claimed_by,
                RequestId = r.request_id,
                OrderTimeUtc = DateTime.SpecifyKind(r.order_time_utc, DateTimeKind.Utc),
                UpdatedAtUtc = DateTime.SpecifyKind(r.updated_at_utc, DateTimeKind.Utc),
            }).ToList();
        }

        public async Task<IEnumerable<KernelAlarmView>> GetAlarms(string siteId, int? rmsId = null, int? limit = 100)
        {
            var schema = database.From<vehicle_alarm>();
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            if (rmsId.HasValue) schema = schema.Where(x => x.rms_id == rmsId.Value);
            var rows = await schema.Select();
            var ordered = rows.OrderByDescending(x => x.at_utc);
            var sliced = limit is > 0 ? ordered.Take(limit.Value) : ordered;
            return sliced.Select(r => new KernelAlarmView
            {
                AlarmId = r.alarm_id,
                SiteId = r.site_id,
                RmsId = r.rms_id,
                Level = r.level,
                Kind = r.kind,
                Message = r.message,
                Code = r.code,
                ParamsJson = r.params_json,
                Layer = r.layer,
                CellIdx = r.cell_idx,
                RouteId = r.route_id,
                AtUtc = DateTime.SpecifyKind(r.at_utc, DateTimeKind.Utc),
                ClearedAtUtc = r.cleared_at_utc.HasValue ? DateTime.SpecifyKind(r.cleared_at_utc.Value, DateTimeKind.Utc) : null,
            }).ToList();
        }

        public async Task<IEnumerable<KernelUserOpView>> GetUserOps(string siteId, int? limit = 100)
        {
            var schema = database.From<wcs_user_op>();
            if (!string.IsNullOrWhiteSpace(siteId)) schema = schema.Where(x => x.site_id == siteId);
            var rows = await schema.Select();
            var ordered = rows.OrderByDescending(x => x.op_id);
            var sliced = limit is > 0 ? ordered.Take(limit.Value) : ordered;
            return sliced.Select(r => new KernelUserOpView
            {
                OpId = r.op_id,
                SiteId = r.site_id,
                OperationId = r.operation_id,
                OpType = r.op_type,
                TargetType = r.target_type,
                TargetId = r.target_id,
                OperatorId = r.operator_id,
                Reason = r.reason,
                AuthorizationState = r.authorization_state,
                RequestedAtUtc = DateTime.SpecifyKind(r.requested_at_utc, DateTimeKind.Utc),
            }).ToList();
        }
    }
}
