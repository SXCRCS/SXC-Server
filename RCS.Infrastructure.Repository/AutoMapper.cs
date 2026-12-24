using AutoMapper;
using Kean.Domain;
using Kean.Domain.Device.Models;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using Kean.Infrastructure.Utilities;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.ClientModel.Primitives;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 模型映射配置
    /// </summary>
    public sealed class AutoMapper : Profile
    {
        /// <summary>
        /// 初始化 Kean.Application.Repository.AutoMapper 类的新实例
        /// </summary>
        public AutoMapper()
        {
            AllowNullCollections = true;
            // 同名字段自动对应，这里只写名字不同的
            // 四向车货位表 WCS_CELL
            CreateMap<Domain.Device.Models.WCSCELL, WCS_CELL>()
            .ForMember(entity => entity.GuidNew, options => options.MapFrom(model => model.Guid))
            .ReverseMap();
            // 四向车任务表 rms_tasks
            CreateMap<Domain.Device.Models.RMSTasks, rms_tasks>()
            .ForMember(entity => entity.remarkGuid, options => options.MapFrom(model => model.RemarkGuid))
            .ReverseMap();
            // 字典表 sys_dict_data：特殊类型、特殊位置
            CreateMap<Domain.Device.Models.DictDataRep, sys_dict_data>()
            .ReverseMap();
            // 车表 rms_vehicles：实时更新车的信息
            CreateMap<rms_vehicles, Domain.Device.Models.Rms_vehicles>();
            // 四向车任务历史表 rms_tasks_his
            CreateMap<Domain.Device.Models.Rmstasks_his, rms_tasks_his>()
            .ReverseMap();
            // 四向车小任务表
            CreateMap<rms_instructions, Domain.Device.Models.Rms_instructions>()
             .ForMember(model => model.ifPassDoor, options => options.MapFrom(entity => entity.IFPassDoor))
             .ReverseMap();

            CreateMap<Domain.Basic.Models.Role, T_SYS_ROLE>()
                .ForMember(entity => entity.ROLE_ID, options => options.MapFrom(model => model.Id))
                .ForMember(entity => entity.ROLE_NAME, options => options.MapFrom(model => model.Name))
                .ForMember(entity => entity.ROLE_REMARK, options => options.MapFrom(model => model.Remark));

            CreateMap<Domain.Basic.Models.User, T_SYS_USER>()
                .ForMember(entity => entity.USER_ID, options => options.MapFrom(model => model.Id))
                .ForMember(entity => entity.USER_NAME, options => options.MapFrom(model => model.Name))
                .ForMember(entity => entity.USER_ACCOUNT, options => options.MapFrom(model => model.Account));

            CreateMap<Domain.Interface.Models.Protocol, T_INF_INPUT>()
                .ForMember(entity => entity.INPUT_ID, options => options.MapFrom(model => model.Id))
                .ForMember(entity => entity.INPUT_TIME, options => options.MapFrom(model => model.Timestamp))
                .ForMember(entity => entity.INPUT_TIMEOUT, options => options.MapFrom(model => model.Timeout))
                .ForMember(entity => entity.INPUT_SOURCE, options => options.MapFrom(model => model.Scope))
                .ForMember(entity => entity.INPUT_FUNC, options => options.MapFrom(model => model.Function))
                .ForMember(entity => entity.INPUT_UNIQUE, options => options.MapFrom(model => model.Unique))
                .ForMember(entity => entity.INPUT_DATA, options => options.MapFrom(model => model.Data == null ? null : JsonHelper.Serialize(model.Data)))
                .ForMember(entity => entity.INPUT_MSG, options => options.MapFrom(model => model.Message))
                .ForMember(entity => entity.EXEC_COUNT, options => options.MapFrom(model => model.Executed))
                .ReverseMap()
                .ForMember(model => model.Data, options => options.MapFrom(entity => entity.INPUT_DATA == null ? null : JsonHelper.Deserialize(entity.INPUT_DATA)));

            CreateMap<Domain.Interface.Models.Protocol, T_INF_OUTPUT>()
                .ForMember(entity => entity.OUTPUT_ID, options => options.MapFrom(model => model.Id))
                .ForMember(entity => entity.OUTPUT_TIME, options => options.MapFrom(model => model.Timestamp))
                .ForMember(entity => entity.OUTPUT_TIMEOUT, options => options.MapFrom(model => model.Timeout))
                .ForMember(entity => entity.OUTPUT_TARGET, options => options.MapFrom(model => model.Scope))
                .ForMember(entity => entity.OUTPUT_FUNC, options => options.MapFrom(model => model.Function))
                .ForMember(entity => entity.OUTPUT_UNIQUE, options => options.MapFrom(model => model.Unique))
                .ForMember(entity => entity.OUTPUT_DATA, options => options.MapFrom(model => model.Data == null ? null : JsonHelper.Serialize(model.Data)))
                .ForMember(entity => entity.OUTPUT_MSG, options => options.MapFrom(model => model.Message))
                .ForMember(entity => entity.EXEC_COUNT, options => options.MapFrom(model => model.Executed))
                .ReverseMap()
                .ForMember(model => model.Data, options => options.MapFrom(entity => entity.OUTPUT_DATA == null ? null : JsonHelper.Deserialize(entity.OUTPUT_DATA)));

            CreateMap<Domain.Interface.Models.Protocol, T_INF_HIS>()
                .ForMember(entity => entity.INF_TYPE, options => options.MapFrom(model => model.Type))
                .ForMember(entity => entity.INF_SCOPE, options => options.MapFrom(model => model.Scope))
                .ForMember(entity => entity.INF_FUNC, options => options.MapFrom(model => model.Function))
                .ForMember(entity => entity.INF_UNIQUE, options => options.MapFrom(model => model.Unique))
                .ForMember(entity => entity.INF_MSG, options => options.MapFrom(model => model.Message))
                .ForMember(entity => entity.INF_TIME, options => options.MapFrom(model => model.Timestamp))
                .ForMember(entity => entity.LOG_TIME, options => options.MapFrom(model => DateTime.Now))
                .ForMember(entity => entity.EXEC_INDEX, options => options.MapFrom(model => model.Executed))
                .ForMember(entity => entity.EXEC_RESULT, options => options.MapFrom(model => model.Result))
                .ForMember(entity => entity.EXEC_REMARK, options => options.MapFrom(model => model.Remark));
            CreateMap<Domain.Device.Models.Device, T_DEVICE_MAIN>()
                .ForMember(entity => entity.DEVICE_ID, options => options.MapFrom(model => model.Id))
                .ForMember(entity => entity.DEVICE_TYPE, options => options.MapFrom(model => model.Type))
                .ForMember(entity => entity.DEVICE_DRIVER, options => options.MapFrom(model => model.Driver.Name))
                .ForMember(entity => entity.DEVICE_PARAMS, options => options.MapFrom(model => model.Parameter.ToString(Formatting.None)))
                .ForMember(entity => entity.DEVICE_ROUTES, options => options.MapFrom(model => string.Join(',', model.Routes)))
                .ForMember(entity => entity.DEVICE_CAPACITY, options => options.MapFrom(model => model.Capacity))
                .ForMember(entity => entity.DEVICE_LOADED, options => options.MapFrom(model => model.Loaded))
                .ForMember(entity => entity.DEVICE_STATUS, options => options.MapFrom(model => model.State))
                .ForMember(entity => entity.DEVICE_ERROR, options => options.MapFrom(model => model.Error))
                .ForMember(entity => entity.DEVICE_TASK, options => options.MapFrom(model => model.Instruction))
                .ForMember(entity => entity.DEVICE_LOCK, options => options.MapFrom(model => string.Join(',', model.Locked)))
                .ForMember(entity => entity.DEVICE_DATA, options => options.MapFrom(model => model.Data.ToString(Formatting.None)))
                .ForMember(entity => entity.DEVICE_FLAG, options => options.MapFrom(model => model.Enabled))
                .ForMember(entity => entity.DEVICE_STATUS_TIME, options => options.MapFrom(model => model.Timestamp))
                .ReverseMap()
                .ForMember(model => model.Driver, options => options.MapFrom(entity => Domain.Device.Drivers.Factory.LoadDriverType(entity.DEVICE_DRIVER)))
                .ForMember(model => model.Parameter, options => options.MapFrom(entity => JObject.Parse(entity.DEVICE_PARAMS)))
                .ForMember(model => model.Routes, options => options.MapFrom(entity => JsonHelper.Deserialize<int[]>($"[{entity.DEVICE_ROUTES}]")))
                .ForMember(model => model.Locked, options => options.MapFrom(entity => JsonHelper.Deserialize<int[]>($"[{entity.DEVICE_LOCK}]")))
                .ForMember(model => model.Data, options => options.MapFrom(entity => JObject.Parse(entity.DEVICE_DATA)));

            ///Kevin  路径映射
            CreateMap<Domain.Device.Models.Route, T_DEVICE_ROUTE>()
                .ForMember(entity => entity.ROUTE_ID, options => options.MapFrom(model => model.Id))
                .ForMember(entity => entity.ROUTE_START, options => options.MapFrom(model => model.Start))
                .ForMember(entity => entity.ROUTE_END, options => options.MapFrom(model => model.End))
                .ForMember(entity => entity.ROUTE_WEIGHT, options => options.MapFrom(model => model.Weight))
                .ForMember(entity => entity.ROUTE_LOAD, options => options.MapFrom(model => model.Load))
                .ForMember(entity => entity.ROUTE_STATUS, options => options.MapFrom(model => model.Healthy))
                .ForMember(entity => entity.ROUTE_FLAG, options => options.MapFrom(model => model.Enabled))
                .ForMember(entity => entity.ROUTE_CHECK, options => options.MapFrom(model => model.Check))
                .ForMember(entity => entity.ROUTE_ACTION, options => options.MapFrom(model => model.Action))
                .ReverseMap();

            CreateMap<Domain.Device.Models.Instruction, T_DEVICE_TASK>()
                .ForMember(entity => entity.TASK_ID, options => options.MapFrom(model => model.Id))
                .ForMember(entity => entity.TASK_GROUP, options => options.MapFrom(model => model.Task))
                .ForMember(entity => entity.TASK_BARCODE, options => options.MapFrom(model => model.Barcode))
                .ForMember(entity => entity.TASK_LEVEL, options => options.MapFrom(model => model.Priority))
                .ForMember(entity => entity.TASK_ORDER, options => options.MapFrom(model => model.Index))
                .ForMember(entity => entity.TASK_TYPE, options => options.MapFrom(model => model.Type))
                .ForMember(entity => entity.TASK_START, options => options.MapFrom(model => model.Original))
                .ForMember(entity => entity.TASK_START_DEVICE, options => options.MapFrom(model => model.OriginalDevice))
                .ForMember(entity => entity.TASK_START_COORD, options => options.MapFrom(model => model.OriginalCoordinate))
                .ForMember(entity => entity.TASK_END, options => options.MapFrom(model => model.Destination))
                .ForMember(entity => entity.TASK_END_DEVICE, options => options.MapFrom(model => model.DestinationDevice))
                .ForMember(entity => entity.TASK_END_COORD, options => options.MapFrom(model => model.DestinationCoordinate))
                .ForMember(entity => entity.TASK_PARAMS, options => options.MapFrom(model => model.Parameters))
                .ForMember(entity => entity.TASK_ROUTE, options => options.MapFrom(model => model.Route))
                .ForMember(entity => entity.TASK_NUMBER, options => options.MapFrom(model => model.Number))
                .ForMember(entity => entity.TASK_TIME, options => options.MapFrom(model => model.Timestamp))
                .ForMember(entity => entity.TASK_STATUS, options => options.MapFrom(model => model.State))
                .ForMember(entity => entity.TASK_ERROR, options => options.MapFrom(model => model.errorInformation))
                .ForMember(entity => entity.INSTRUCTIONS_NO, options => options.MapFrom(model => model.Instruction_No))
                .ForMember(entity => entity.DEVICE_INDEX, options => options.MapFrom(model => model.deviceIndex))
                .ForMember(entity => entity.DEVICE_COMMAND_INDEX, options => options.MapFrom(model => model.Command))
                .ForMember(entity => entity.AHEAD_DETECT, options => options.MapFrom(model => model.Detect))
                .ForMember(entity => entity.SEND_COUNT, options => options.MapFrom(model => model.sendCount))
                .ForMember(entity => entity.REMARK, options => options.MapFrom(model => model.remark))
                .ForMember(entity => entity.CURRENT_LOCATION, options => options.MapFrom(model => model.currentLocation))
                .ReverseMap()
                .ForMember(model => model.Feedback, options => options.MapFrom(entity => entity.START_TIME));

            // 四向车：T_DEVICE_MAIN（DEVICE_TYPE = FourWayVehicle）-> WCSDEVICE。实时状态在 rms_vehicles 和内存里，不从这里取
            CreateMap<T_DEVICE_MAIN, Domain.Device.Models.WCSDEVICE>(MemberList.None)
                .ForMember(model => model.DeviceId, options => options.MapFrom(entity => int.Parse(entity.DEVICE_ID)))
                .ForMember(model => model.DeviceNo, options => options.MapFrom(entity => int.Parse(entity.DEVICE_ID)))
                .ForMember(model => model.Enabled, options => options.MapFrom(entity => entity.DEVICE_FLAG))
                .ForMember(model => model.Parameter, options => options.MapFrom(entity => JObject.Parse(entity.DEVICE_PARAMS)))
                .ForMember(model => model.Driver, options => options.MapFrom(entity => Domain.Device.Drivers.Factory.LoadDriverType(entity.DEVICE_DRIVER)));

            // ===== 内核（RCS.Domain.Kernel）模型映射 =====
            // WCS_CELL（可空只读实体）-> KernelWcsCellModel
            // 用可空的 KernelWcsCellSource 读：WCS_CELL 是非空 int，读到 NULL 会变成 0
            CreateMap<KernelWcsCellSource, KernelWcsCellModel>()
                .ForMember(model => model.CellCode, options => options.MapFrom(entity => entity.cell_code))
                .ForMember(model => model.FZ, options => options.MapFrom(entity => entity.f_z))
                .ForMember(model => model.FX, options => options.MapFrom(entity => entity.f_x))
                .ForMember(model => model.FY, options => options.MapFrom(entity => entity.f_y))
                .ForMember(model => model.CellType, options => options.MapFrom(entity => entity.cell_type))
                .ForMember(model => model.DoubleFork, options => options.MapFrom(entity => entity.double_fork))
                .ForMember(model => model.GroupCell, options => options.MapFrom(entity => entity.group_cell))
                .ForMember(model => model.XSeer, options => options.MapFrom(entity => entity.x_seer))
                .ForMember(model => model.YSeer, options => options.MapFrom(entity => entity.y_seer))
                .ForMember(model => model.IsDelete, options => options.MapFrom(entity => entity.is_delete))
                .ForMember(model => model.CellStatus, options => options.MapFrom(entity => entity.cell_status))
                .ForMember(model => model.CellCodeRms, options => options.MapFrom(entity => entity.cell_code_rms));

            // sys_dict_data -> KernelDictModel
            CreateMap<sys_dict_data, KernelDictModel>()
                .ForMember(model => model.Code, options => options.MapFrom(entity => entity.code))
                .ForMember(model => model.Value, options => options.MapFrom(entity => entity.value));

            // T_DEVICE_MAIN（提升机行）-> KernelLiftDeviceModel
            CreateMap<T_DEVICE_MAIN, KernelLiftDeviceModel>()
                .ForMember(model => model.DeviceId, options => options.MapFrom(entity => entity.DEVICE_ID))
                .ForMember(model => model.Params, options => options.MapFrom(entity => entity.DEVICE_PARAMS))
                .ForMember(model => model.Enabled, options => options.MapFrom(entity => entity.DEVICE_FLAG));

            // site_config <-> SiteConfigModel
            CreateMap<SiteConfigModel, site_config>()
                .ForMember(entity => entity.site_id, options => options.MapFrom(model => model.SiteId))
                .ForMember(entity => entity.config_version, options => options.MapFrom(model => model.ConfigVersion))
                .ForMember(entity => entity.build_id, options => options.MapFrom(model => model.BuildId))
                .ForMember(entity => entity.schema_version, options => options.MapFrom(model => model.SchemaVersion))
                .ForMember(entity => entity.width, options => options.MapFrom(model => model.Width))
                .ForMember(entity => entity.height, options => options.MapFrom(model => model.Height))
                .ForMember(entity => entity.tick_ms, options => options.MapFrom(model => model.TickMs))
                .ForMember(entity => entity.kernel_params_json, options => options.MapFrom(model => model.KernelParamsJson))
                .ForMember(entity => entity.evasion_params_json, options => options.MapFrom(model => model.EvasionParamsJson))
                .ForMember(entity => entity.layers_json, options => options.MapFrom(model => model.LayersJson))
                .ForMember(entity => entity.site_rules_json, options => options.MapFrom(model => model.SiteRulesJson))
                .ForMember(entity => entity.content_hash, options => options.MapFrom(model => model.ContentHash))
                .ForMember(entity => entity.published_at_utc, options => options.MapFrom(model => model.PublishedAtUtc))
                .ForMember(entity => entity.created_by, options => options.MapFrom(model => model.CreatedBy))
                .ReverseMap()
                .ForMember(model => model.PublishedAtUtc, options => options.MapFrom(entity => Utc(entity.published_at_utc)));

            // cell <-> SiteCellModel
            CreateMap<SiteCellModel, cell>()
                .ForMember(entity => entity.site_id, options => options.MapFrom(model => model.SiteId))
                .ForMember(entity => entity.build_id, options => options.MapFrom(model => model.BuildId))
                .ForMember(entity => entity.layer, options => options.MapFrom(model => model.Layer))
                .ForMember(entity => entity.cell_idx, options => options.MapFrom(model => model.CellIdx))
                .ForMember(entity => entity.x, options => options.MapFrom(model => model.X))
                .ForMember(entity => entity.y, options => options.MapFrom(model => model.Y))
                .ForMember(entity => entity.cell_code, options => options.MapFrom(model => model.CellCode))
                .ForMember(entity => entity.cell_type, options => options.MapFrom(model => model.CellType))
                .ForMember(entity => entity.default_axis, options => options.Ignore())
                .ForMember(entity => entity.allowed_out, options => options.MapFrom(model => model.AllowedOut))
                .ForMember(entity => entity.scarcity_weight, options => options.MapFrom(model => model.ScarcityWeight))
                .ForMember(entity => entity.no_stop, options => options.MapFrom(model => model.NoStop))
                .ForMember(entity => entity.key_cell, options => options.MapFrom(model => model.KeyCell))
                .ForMember(entity => entity.group_code, options => options.MapFrom(model => model.GroupCode))
                .ForMember(entity => entity.loaded_no_entry, options => options.MapFrom(model => model.LoadedNoEntry))
                .ForMember(entity => entity.loaded_no_stop, options => options.MapFrom(model => model.LoadedNoStop))
                .ForMember(entity => entity.empty_no_entry, options => options.MapFrom(model => model.EmptyNoEntry))
                .ReverseMap();

            // lane <-> SiteLaneModel
            CreateMap<SiteLaneModel, lane>()
                .ForMember(entity => entity.site_id, options => options.MapFrom(model => model.SiteId))
                .ForMember(entity => entity.build_id, options => options.MapFrom(model => model.BuildId))
                .ForMember(entity => entity.layer, options => options.MapFrom(model => model.Layer))
                .ForMember(entity => entity.lane_id, options => options.MapFrom(model => model.LaneId))
                .ForMember(entity => entity.axis, options => options.MapFrom(model => model.Axis))
                .ForMember(entity => entity.allowed_directions, options => options.MapFrom(model => model.AllowedDirections))
                .ForMember(entity => entity.dead_end, options => options.MapFrom(model => model.DeadEnd))
                .ReverseMap();

            // lane_cell <-> SiteLaneCellModel
            CreateMap<SiteLaneCellModel, lane_cell>()
                .ForMember(entity => entity.site_id, options => options.MapFrom(model => model.SiteId))
                .ForMember(entity => entity.build_id, options => options.MapFrom(model => model.BuildId))
                .ForMember(entity => entity.layer, options => options.MapFrom(model => model.Layer))
                .ForMember(entity => entity.lane_id, options => options.MapFrom(model => model.LaneId))
                .ForMember(entity => entity.seq, options => options.MapFrom(model => model.Seq))
                .ForMember(entity => entity.cell_idx, options => options.MapFrom(model => model.CellIdx))
                .ReverseMap();

            // resource_definition <-> SiteResourceModel
            CreateMap<SiteResourceModel, resource_definition>()
                .ForMember(entity => entity.site_id, options => options.MapFrom(model => model.SiteId))
                .ForMember(entity => entity.build_id, options => options.MapFrom(model => model.BuildId))
                .ForMember(entity => entity.layer, options => options.MapFrom(model => model.Layer))
                .ForMember(entity => entity.resource_id, options => options.MapFrom(model => model.ResourceId))
                .ForMember(entity => entity.resource_kind, options => options.MapFrom(model => model.ResourceKind))
                .ForMember(entity => entity.name, options => options.MapFrom(model => model.Name))
                .ForMember(entity => entity.policy, options => options.MapFrom(model => model.Policy))
                .ForMember(entity => entity.capacity, options => options.MapFrom(model => model.Capacity))
                .ForMember(entity => entity.cells_json, options => options.MapFrom(model => model.CellsJson))
                .ForMember(entity => entity.params_json, options => options.MapFrom(model => model.ParamsJson))
                .ReverseMap();

            // 内核持久化表 <-> 模型（Kean.Domain.Kernel.Models.*Model，字段与实体同名，按名映射；读库时间先经 KernelEntityUtc.AsUtc 标 UTC 再映射）
            CreateMap<DeviceTaskModel, device_task>().ReverseMap();
            // 设备任务归档：device_task → device_task_his（列同名，按名映射）
            CreateMap<device_task, device_task_his>();
            CreateMap<device_task_his, DeviceTaskModel>();
            CreateMap<KernelJobModel, kernel_job>().ReverseMap();
            CreateMap<kernel_job, kernel_job_his>();
            CreateMap<OutboxMsgModel, outbox_msg>().ReverseMap();
            CreateMap<outbox_msg, outbox_msg_his>();
            CreateMap<KernelAuditModel, kernel_audit>().ReverseMap();
            CreateMap<kernel_audit, kernel_audit_his>();
            CreateMap<VehicleAlarmModel, vehicle_alarm>().ReverseMap();
            CreateMap<SysLogModel, T_SYS_LOG>().ReverseMap();
            CreateMap<VehicleOccupancyModel, vehicle_occupancy>().ReverseMap();
            CreateMap<SiteRuntimeModel, site_runtime>().ReverseMap();
            CreateMap<TickEpochModel, tick_epoch>().ReverseMap();
            CreateMap<VehicleRuntimeModel, vehicle_runtime>().ReverseMap();
            CreateMap<RouteModel, route>().ReverseMap();
            CreateMap<RouteStepModel, route_step>().ReverseMap();
            CreateMap<VehicleIntentModel, vehicle_intent>().ReverseMap();
            CreateMap<KernelOperationModel, kernel_operation>().ReverseMap();
            CreateMap<LeaseModel, lease>().ReverseMap();
            // 移动请求账本 + 认领关闭 fence
            CreateMap<MoveRequestModel, move_request>().ReverseMap();
            CreateMap<move_request, move_request_his>();
            CreateMap<ClaimFenceModel, claim_fence>().ReverseMap();
            CreateMap<WcsUserOpModel, wcs_user_op>().ReverseMap();

            // rms_tasks -> BusinessTask
            CreateMap<rms_tasks, BusinessTask>()
                .ConstructUsing(entity => new BusinessTask(
                    entity.Task_no,
                    entity.Relative_task_no,
                    entity.task_kind,
                    entity.status,
                    entity.Start_cell == null ? "" : entity.Start_cell.Trim(),
                    entity.End_Cell == null ? "" : entity.End_Cell.Trim(),
                    entity.pallet_barcode,
                    entity.task_level,
                    entity.create_time,
                    entity.Rms_Id,
                    string.IsNullOrWhiteSpace(entity.job_id) ? null : entity.job_id.Trim(),
                    entity.remark))
                .ForAllMembers(options => options.Ignore());
        }

        /// <summary>读库时间标为 UTC（内核时间字段按 UTC 存）</summary>
        private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
    }
}
