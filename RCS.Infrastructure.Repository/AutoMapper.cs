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

            //四项车创建的map  
            //四项车货位的map对应表 WCS_CELL表
            //对应表的 cell_id 主键ID
            //校验过了  Kevin 
            CreateMap<Domain.Device.Models.WCSCELL, WCS_CELL>()
            .ForMember(entity => entity.cell_Id, options => options.MapFrom(model => model.cell_Id))
            .ForMember(entity => entity.ware_house, options => options.MapFrom(model => model.ware_house))
            .ForMember(entity => entity.lane_way, options => options.MapFrom(model => model.lane_way))
            .ForMember(entity => entity.cell_code, options => options.MapFrom(model => model.cell_code))
            .ForMember(entity => entity.cell_code_wms, options => options.MapFrom(model => model.cell_code_wms))
            .ForMember(entity => entity.cell_code_rms, options => options.MapFrom(model => model.cell_code_rms))
            .ForMember(entity => entity.x_seer, options => options.MapFrom(model => model.x_seer))
            .ForMember(entity => entity.y_seer, options => options.MapFrom(model => model.y_seer))
            .ForMember(entity => entity.cell_type, options => options.MapFrom(model => model.cell_type))
            .ForMember(entity => entity.is_edge, options => options.MapFrom(model => model.is_edge))
            .ForMember(entity => entity.group_cell, options => options.MapFrom(model => model.group_cell))
            .ForMember(entity => entity.area, options => options.MapFrom(model => model.area))
            .ForMember(entity => entity.cell_status, options => options.MapFrom(model => model.cell_status))
            .ForMember(entity => entity.cell_status_rms, options => options.MapFrom(model => model.cell_status_rms))
            .ForMember(entity => entity.run_status, options => options.MapFrom(model => model.run_status))
            .ForMember(entity => entity.run_status_rms, options => options.MapFrom(model => model.run_status_rms))
            .ForMember(entity => entity.f_z, options => options.MapFrom(model => model.f_z))
            .ForMember(entity => entity.f_x, options => options.MapFrom(model => model.f_x))
            .ForMember(entity => entity.f_y, options => options.MapFrom(model => model.f_y))
            .ForMember(entity => entity.pallet_barcode, options => options.MapFrom(model => model.pallet_barcode))
            .ForMember(entity => entity.stack, options => options.MapFrom(model => model.stack))
            .ForMember(entity => entity.double_fork, options => options.MapFrom(model => model.double_fork))
            .ForMember(entity => entity.create_time, options => options.MapFrom(model => model.create_time))
            .ForMember(entity => entity.update_time, options => options.MapFrom(model => model.update_time))
            .ForMember(entity => entity.is_delete, options => options.MapFrom(model => model.is_delete))
            .ForMember(entity => entity.GroupDirection, options => options.MapFrom(model => model.GroupDirection))
            .ForMember(entity => entity.cell_InRelation, options => options.MapFrom(model => model.cell_InRelation))
            .ForMember(entity => entity.ChannelDirection, options => options.MapFrom(model => model.ChannelDirection))
            .ForMember(entity => entity.ReserveStorge, options => options.MapFrom(model => model.ReserveStorge))
            .ForMember(entity => entity.coefficient, options => options.MapFrom(model => model.coefficient))
            .ForMember(entity => entity.GuidNew, options => options.MapFrom(model => model.Guid))
            .ForMember(entity => entity.MappingStation, options => options.MapFrom(model => model.MappingStation))
            .ReverseMap();







            //四向车创建得rms_tasks 四项车任务表
            //校验过
            CreateMap<Domain.Device.Models.RMSTasks, rms_tasks>()
            .ForMember(entity => entity.Task_id, options => options.MapFrom(model => model.Task_id))
            .ForMember(entity => entity.Task_no, options => options.MapFrom(model => model.Task_no))
            .ForMember(entity => entity.Relative_task_no, options => options.MapFrom(model => model.Relative_task_no))
            .ForMember(entity => entity.Start_Device, options => options.MapFrom(model => model.Start_Device))
            .ForMember(entity => entity.Start_cell, options => options.MapFrom(model => model.Start_cell))
            .ForMember(entity => entity.End_Device, options => options.MapFrom(model => model.End_Device))
            .ForMember(entity => entity.End_Cell, options => options.MapFrom(model => model.End_Cell))
            .ForMember(entity => entity.Current_Cell, options => options.MapFrom(model => model.Current_Cell))
            .ForMember(entity => entity.Rms_Id, options => options.MapFrom(model => model.Rms_Id))
            .ForMember(entity => entity.Rms_no, options => options.MapFrom(model => model.Rms_no))
            .ForMember(entity => entity.pallet_barcode, options => options.MapFrom(model => model.pallet_barcode))
            .ForMember(entity => entity.status, options => options.MapFrom(model => model.status))
            .ForMember(entity => entity.origin_pallet_barcode, options => options.MapFrom(model => model.origin_pallet_barcode))
            .ForMember(entity => entity.deal_flag, options => options.MapFrom(model => model.deal_flag))
            .ForMember(entity => entity.task_level, options => options.MapFrom(model => model.task_level))
            .ForMember(entity => entity.remark, options => options.MapFrom(model => model.remark))
            .ForMember(entity => entity.task_kind, options => options.MapFrom(model => model.task_kind))
            .ForMember(entity => entity.br_back, options => options.MapFrom(model => model.br_back))
            .ForMember(entity => entity.start_time, options => options.MapFrom(model => model.start_time))
            .ForMember(entity => entity.end_time, options => options.MapFrom(model => model.end_time))
            .ForMember(entity => entity.create_time, options => options.MapFrom(model => model.create_time))
            .ForMember(entity => entity.update_time, options => options.MapFrom(model => model.update_time))
            .ForMember(entity => entity.wait_rms, options => options.MapFrom(model => model.wait_rms))
            .ForMember(entity => entity.suspend, options => options.MapFrom(model => model.suspend))
            .ForMember(entity => entity.wms_flag, options => options.MapFrom(model => model.wms_flag))
            .ForMember(entity => entity.End_Z, options => options.MapFrom(model => model.End_Z))
            .ForMember(entity => entity.Start_Z, options => options.MapFrom(model => model.Start_Z))
            .ForMember(entity => entity.Error_SplitStatus, options => options.MapFrom(model => model.Error_SplitStatus))
            .ForMember(entity => entity.ChangerLayerLockedOut, options => options.MapFrom(model => model.ChangerLayerLockedOut))
            .ForMember(entity => entity.ChangerLayerLockedIn, options => options.MapFrom(model => model.ChangerLayerLockedIn))
            .ForMember(entity => entity.CannelVehical, options => options.MapFrom(model => model.CannelVehical))
            .ForMember(entity => entity.remarkGuid, options => options.MapFrom(model => model.RemarkGuid))
            .ReverseMap();






            //四向车创建的字典表sys_dict_data  用来定义特殊类型 或者特殊位置  
            //Kevin  校验过了
            CreateMap<Domain.Device.Models.DictDataRep, sys_dict_data>()
            .ForMember(entity => entity.Id, options => options.MapFrom(model => model.Id))
            .ForMember(entity => entity.dict_type_id, options => options.MapFrom(model => model.dict_type_id))
            .ForMember(entity => entity.value, options => options.MapFrom(model => model.value))
            .ForMember(entity => entity.code, options => options.MapFrom(model => model.code))
            .ForMember(entity => entity.order_no, options => options.MapFrom(model => model.order_no))
            .ForMember(entity => entity.remark, options => options.MapFrom(model => model.remark))
            .ForMember(entity => entity.status, options => options.MapFrom(model => model.status))
            .ForMember(entity => entity.create_time, options => options.MapFrom(model => model.create_time))
            .ForMember(entity => entity.update_time, options => options.MapFrom(model => model.update_time))
            .ReverseMap();


            //四向车 创建的车表rms_vehicles 时时记录更新车信息
            CreateMap<rms_vehicles, Domain.Device.Models.Rms_vehicles>()
                .ForMember(entity => entity.rms_id, options => options.MapFrom(model => model.rms_id))
                .ForMember(entity => entity.rms_name, options => options.MapFrom(model => model.rms_name))
                .ForMember(entity => entity.current_cell, options => options.MapFrom(model => model.current_cell))
                .ForMember(entity => entity.real_cell, options => options.MapFrom(model => model.real_cell))
                .ForMember(entity => entity.auto, options => options.MapFrom(model => model.auto))
                .ForMember(entity => entity.hand_status, options => options.MapFrom(model => model.hand_status))
                .ForMember(entity => entity.battey, options => options.MapFrom(model => model.battey))
                .ForMember(entity => entity.batteing, options => options.MapFrom(model => model.batteing))
                .ForMember(entity => entity.rms_ip, options => options.MapFrom(model => model.rms_ip))
                .ForMember(entity => entity.port, options => options.MapFrom(model => model.port))
                .ForMember(entity => entity.rms_status, options => options.MapFrom(model => model.rms_status))
                .ForMember(entity => entity.current_layer, options => options.MapFrom(model => model.current_layer))
                .ForMember(entity => entity.jack_status, options => options.MapFrom(model => model.jack_status))
                .ForMember(entity => entity.connected, options => options.MapFrom(model => model.connected))
                .ForMember(entity => entity.create_time, options => options.MapFrom(model => model.create_time))
                .ForMember(entity => entity.update_time, options => options.MapFrom(model => model.update_time))
                .ForMember(entity => entity.wait_other, options => options.MapFrom(model => model.wait_other))
                .ForMember(entity => entity.split, options => options.MapFrom(model => model.split))
                .ForMember(entity => entity.logging, options => options.MapFrom(model => model.logging))
                .ForMember(entity => entity.task_no, options => options.MapFrom(model => model.task_no))
                .ForMember(entity => entity.previousTask_no, options => options.MapFrom(model => model.previousTask_no));





            //四向车创建得rms_tasks_his 四项车任务表历史记录 kevin
            CreateMap<Domain.Device.Models.Rmstasks_his, rms_tasks_his>()
            .ForMember(entity => entity.Task_id, options => options.MapFrom(model => model.Task_id))
            //.ForMember(entity => entity.Tenant_id, options => options.MapFrom(model => model.Tenant_id))
            .ForMember(entity => entity.Task_no, options => options.MapFrom(model => model.Task_no))
            .ForMember(entity => entity.Relative_task_no, options => options.MapFrom(model => model.Relative_task_no))
            .ForMember(entity => entity.Start_Device, options => options.MapFrom(model => model.Start_Device))
            .ForMember(entity => entity.Start_cell, options => options.MapFrom(model => model.Start_cell))
            .ForMember(entity => entity.End_Device, options => options.MapFrom(model => model.End_Device))
            .ForMember(entity => entity.End_Cell, options => options.MapFrom(model => model.End_Cell))
            .ForMember(entity => entity.Current_Cell, options => options.MapFrom(model => model.Current_Cell))
            .ForMember(entity => entity.Rms_Id, options => options.MapFrom(model => model.Rms_Id))
            .ForMember(entity => entity.Rms_no, options => options.MapFrom(model => model.Rms_no))
            .ForMember(entity => entity.pallet_barcode, options => options.MapFrom(model => model.pallet_barcode))
            .ForMember(entity => entity.status, options => options.MapFrom(model => model.status))
            .ForMember(entity => entity.origin_pallet_barcode, options => options.MapFrom(model => model.origin_pallet_barcode))
            .ForMember(entity => entity.deal_flag, options => options.MapFrom(model => model.deal_flag))
            .ForMember(entity => entity.task_level, options => options.MapFrom(model => model.task_level))
            .ForMember(entity => entity.remark, options => options.MapFrom(model => model.remark))
            .ForMember(entity => entity.task_kind, options => options.MapFrom(model => model.task_kind))
            .ForMember(entity => entity.br_back, options => options.MapFrom(model => model.br_back))
            .ForMember(entity => entity.start_time, options => options.MapFrom(model => model.start_time))
            .ForMember(entity => entity.end_time, options => options.MapFrom(model => model.end_time))
            .ForMember(entity => entity.create_time, options => options.MapFrom(model => model.create_time))
            .ForMember(entity => entity.update_time, options => options.MapFrom(model => model.update_time))
            .ForMember(entity => entity.wait_rms, options => options.MapFrom(model => model.wait_rms))
            .ForMember(entity => entity.suspend, options => options.MapFrom(model => model.suspend))
            .ForMember(entity => entity.wms_flag, options => options.MapFrom(model => model.wms_flag))
            .ForMember(entity => entity.End_Z, options => options.MapFrom(model => model.End_Z))
            .ForMember(entity => entity.Start_Z, options => options.MapFrom(model => model.Start_Z))
            .ReverseMap();




            // 四向车小任务表
            //kevin
            CreateMap<rms_instructions, Domain.Device.Models.Rms_instructions>()
             .ForMember(model => model.instructions_Id, options => options.MapFrom(entity => entity.instructions_Id))
            // .ForMember(model => model.tenant_id, options => options.MapFrom(entity => entity.tenant_id))
             .ForMember(model => model.task_no, options => options.MapFrom(entity => entity.task_no))
             .ForMember(model => model.instructions_no, options => options.MapFrom(entity => entity.instructions_no))
             .ForMember(model => model.task_kind, options => options.MapFrom(entity => entity.task_kind))
             .ForMember(model => model.instructions_level, options => options.MapFrom(entity => entity.instructions_level))
             .ForMember(model => model.rms_no, options => options.MapFrom(entity => entity.rms_no))
             .ForMember(model => model.remark, options => options.MapFrom(entity => entity.remark))
             .ForMember(model => model.device_command_index, options => options.MapFrom(entity => entity.device_command_index))
             .ForMember(model => model.status, options => options.MapFrom(entity => entity.status))
             .ForMember(model => model.start_cell, options => options.MapFrom(entity => entity.start_cell))
             .ForMember(model => model.end_cell, options => options.MapFrom(entity => entity.end_cell))
             .ForMember(model => model.current_cell, options => options.MapFrom(entity => entity.current_cell))
             .ForMember(model => model.locked_cell, options => options.MapFrom(entity => entity.locked_cell))
             .ForMember(model => model.another_locked_cell, options => options.MapFrom(entity => entity.another_locked_cell))
             .ForMember(model => model.pallet_barcode, options => options.MapFrom(entity => entity.pallet_barcode))
             .ForMember(model => model.send_count, options => options.MapFrom(entity => entity.send_count))
             .ForMember(model => model.create_time, options => options.MapFrom(entity => entity.create_time))
             .ForMember(model => model.send_time, options => options.MapFrom(entity => entity.send_time))
             .ForMember(model => model.update_time, options => options.MapFrom(entity => entity.update_time))
             .ForMember(model => model.write_conveyor_safe, options => options.MapFrom(entity => entity.write_conveyor_safe))
             .ForMember(model => model.run_fast, options => options.MapFrom(entity => entity.run_fast))
             .ForMember(model => model.pre_up_down, options => options.MapFrom(entity => entity.pre_up_down))
             .ForMember(model => model.CommandType, options => options.MapFrom(entity => entity.CommandType))
             .ForMember(model => model.instructions_no_send, options => options.MapFrom(entity => entity.instructions_no_send))
             .ForMember(model => model.Cache_end_cell, options => options.MapFrom(entity => entity.Cache_end_cell))
             .ForMember(model => model.Cache_locked_cell, options => options.MapFrom(entity => entity.Cache_locked_cell))
             .ForMember(model => model.ForwardRunAndRun, options => options.MapFrom(entity => entity.ForwardRunAndRun))
             .ForMember(model => model.MoreThan20, options => options.MapFrom(entity => entity.MoreThan20))
             .ForMember(model => model.MoreThan20Rec, options => options.MapFrom(entity => entity.MoreThan20Rec))
             .ForMember(model => model.orderIndex, options => options.MapFrom(entity => entity.orderIndex))
             .ForMember(model => model.ifPassDoor, options => options.MapFrom(entity => entity.IFPassDoor))
             .ForMember(model => model.DoorClosingSign, options => options.MapFrom(entity => entity.DoorClosingSign))
             .ForMember(model => model.lastEndCell, options => options.MapFrom(entity => entity.lastEndCell))
             .ForMember(model => model.Cache_end_cell_Last, options => options.MapFrom(entity => entity.Cache_end_cell_Last))
             .ForMember(model => model.LastHandleTime, options => options.MapFrom(entity => entity.LastHandleTime))
             .ForMember(model => model.LastLocked, options => options.MapFrom(entity => entity.LastLocked))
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


            //指定类型 变量名 = JsonHelper.Deserialize<指定类型>(JSON字符串);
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



            //替换的Device为WCSDevice 
            CreateMap<Domain.Device.Models.WCSDEVICE, WCS_DEVICE>()
                 .ForMember(entity => entity.DeviceId, options => options.MapFrom(model => model.DeviceId))
                 .ForMember(entity => entity.DeviceNo, options => options.MapFrom(model => model.DeviceNo))
                 .ForMember(entity => entity.device_kind, options => options.MapFrom(model => model.device_kind))
                 .ForMember(entity => entity.device_name, options => options.MapFrom(model => model.device_name))
                 .ForMember(entity => entity.plc_write_address, options => options.MapFrom(model => model.plc_write_address))
                 .ForMember(entity => entity.wcs_write_address, options => options.MapFrom(model => model.wcs_write_address))
                 .ForMember(entity => entity.plc_write_length, options => options.MapFrom(model => model.plc_write_length))
                 .ForMember(entity => entity.wcs_write_length, options => options.MapFrom(model => model.wcs_write_length))
                 .ForMember(entity => entity.plc_write_db_no, options => options.MapFrom(model => model.plc_write_db_no))
                 .ForMember(entity => entity.wcs_write_db_no, options => options.MapFrom(model => model.wcs_write_db_no))
                 .ForMember(entity => entity.key_device, options => options.MapFrom(model => model.key_device))
                 .ForMember(entity => entity.read_subscription, options => options.MapFrom(model => model.read_subscription))
                 .ForMember(entity => entity.comm_type, options => options.MapFrom(model => model.comm_type))
                 .ForMember(entity => entity.double_fork, options => options.MapFrom(model => model.double_fork))
                 .ForMember(entity => entity.error_code, options => options.MapFrom(model => model.error_code))
                 .ForMember(entity => entity.have_goods, options => options.MapFrom(model => model.have_goods))
                 .ForMember(entity => entity.lock_status, options => options.MapFrom(model => model.lock_status))
                 .ForMember(entity => entity.error_task_no, options => options.MapFrom(model => model.error_task_no))
                 .ForMember(entity => entity.max_send_count, options => options.MapFrom(model => model.max_send_count))
                 .ForMember(entity => entity.send_interval, options => options.MapFrom(model => model.send_interval))
                 .ForMember(entity => entity.local_ip, options => options.MapFrom(model => model.local_ip))
                 .ForMember(entity => entity.local_port, options => options.MapFrom(model => model.local_port))
                 .ForMember(entity => entity.remote_ip, options => options.MapFrom(model => model.remote_ip))
                 .ForMember(entity => entity.remote_port, options => options.MapFrom(model => model.remote_port))
                 .ForMember(entity => entity.pallet_barcode, options => options.MapFrom(model => model.pallet_barcode))
                 .ForMember(entity => entity.connection_setting, options => options.MapFrom(model => model.connection_setting))
                 .ForMember(entity => entity.update_time, options => options.MapFrom(model => model.update_time))
                 .ForMember(entity => entity.device_status, options => options.MapFrom(model => model.device_status))
                 .ForMember(entity => entity.BeDetected1, options => options.MapFrom(model => model.BeDetected1))
                 .ForMember(entity => entity.BeDetected2, options => options.MapFrom(model => model.BeDetected2))
                 .ForMember(entity => entity.BeDetected3, options => options.MapFrom(model => model.BeDetected3))
                 .ForMember(entity => entity.BeDetected4, options => options.MapFrom(model => model.BeDetected4))
                   .ForMember(entity => entity.DEVICE_PARAMS, options => options.MapFrom(model => model.Parameter.ToString(Formatting.None)))
               //  .ForMember(entity => entity.DEVICE_PARAMS, options => options.MapFrom(model => model.DEVICE_PARAMS))
                 // .ForMember(entity => entity.DEVICE_ROUTES, options => options.MapFrom(model => model.Routes))
                 .ForMember(entity => entity.DEVCE_DISABLE, options => options.MapFrom(model => model.DEVCE_DISABLE))
                 .ForMember(entity => entity.DEVICE_TYPE, options => options.MapFrom(model => model.DEVICE_TYPE))
                  .ReverseMap()
                 .ForMember(model => model.Parameter, options => options.MapFrom(entity => JObject.Parse(entity.DEVICE_PARAMS)))
                 .ForMember(model => model.Driver, options => options.MapFrom(entity => Domain.Device.Drivers.Factory.LoadDriverType(entity.DEVICE_DRIVER)))
                 .ForMember(model => model.Routes, options => options.MapFrom(entity => JsonHelper.Deserialize<int[]>($"[{entity.DEVICE_ROUTES}]")));


            CreateMap<Domain.Device.Models.RmsChangeLayer, T_FORCECHANGELAYER>()
                .ForMember(entity => entity.VehicleNumberID, options => options.MapFrom(model => model.VehicleNumberID))
                .ForMember(entity => entity.ChangeLayerLocked, options => options.MapFrom(model => model.ChangeLayerLocked))
                .ForMember(entity => entity.LockedLift, options => options.MapFrom(model => model.LockedLift))
                .ReverseMap();


            //查询main表 通过视图不锁表
            CreateMap<Vdevice, V_DEVICE_MAIN>()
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







            // ===== 内核（RCS.Domain.Kernel）模型映射 =====
            // 1. WCS_CELL（可空只读实体）-> KernelWcsCellModel
            // shk：源实体改为 KernelWcsCellSource，NULL 原样带到领域模型；作用逻辑：公共实体 WCS_CELL 为非空 int，读 NULL 会变 0【内核集成开发规格§1】
            CreateMap<KernelWcsCellSource, KernelWcsCellModel>()
                .ForMember(model => model.CellCode, options => options.MapFrom(entity => entity.cell_code))
                .ForMember(model => model.FZ, options => options.MapFrom(entity => entity.f_z))
                .ForMember(model => model.FX, options => options.MapFrom(entity => entity.f_x))
                .ForMember(model => model.FY, options => options.MapFrom(entity => entity.f_y))
                .ForMember(model => model.CellType, options => options.MapFrom(entity => entity.cell_type))
                .ForMember(model => model.DoubleFork, options => options.MapFrom(entity => entity.double_fork))
                .ForMember(model => model.GroupDirection, options => options.MapFrom(entity => entity.GroupDirection))
                .ForMember(model => model.GroupCell, options => options.MapFrom(entity => entity.group_cell))
                .ForMember(model => model.XSeer, options => options.MapFrom(entity => entity.x_seer))
                .ForMember(model => model.YSeer, options => options.MapFrom(entity => entity.y_seer))
                .ForMember(model => model.IsDelete, options => options.MapFrom(entity => entity.is_delete))
                .ForMember(model => model.CellStatus, options => options.MapFrom(entity => entity.cell_status))
                .ForMember(model => model.CellCodeRms, options => options.MapFrom(entity => entity.cell_code_rms));

            // 2. sys_dict_data -> KernelDictModel
            CreateMap<sys_dict_data, KernelDictModel>()
                .ForMember(model => model.Code, options => options.MapFrom(entity => entity.code))
                .ForMember(model => model.Value, options => options.MapFrom(entity => entity.value));

            // shk：T_DEVICE_MAIN（提升机行）-> KernelLiftDeviceModel
            CreateMap<T_DEVICE_MAIN, KernelLiftDeviceModel>()
                .ForMember(model => model.DeviceId, options => options.MapFrom(entity => entity.DEVICE_ID))
                .ForMember(model => model.Params, options => options.MapFrom(entity => entity.DEVICE_PARAMS))
                .ForMember(model => model.Enabled, options => options.MapFrom(entity => entity.DEVICE_FLAG));

            // 3. site_config <-> SiteConfigModel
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

            // 4. cell <-> SiteCellModel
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

            // 5. lane <-> SiteLaneModel
            CreateMap<SiteLaneModel, lane>()
                .ForMember(entity => entity.site_id, options => options.MapFrom(model => model.SiteId))
                .ForMember(entity => entity.build_id, options => options.MapFrom(model => model.BuildId))
                .ForMember(entity => entity.layer, options => options.MapFrom(model => model.Layer))
                .ForMember(entity => entity.lane_id, options => options.MapFrom(model => model.LaneId))
                .ForMember(entity => entity.axis, options => options.MapFrom(model => model.Axis))
                .ForMember(entity => entity.allowed_directions, options => options.MapFrom(model => model.AllowedDirections))
                .ForMember(entity => entity.dead_end, options => options.MapFrom(model => model.DeadEnd))
                .ReverseMap();

            // 6. lane_cell <-> SiteLaneCellModel
            CreateMap<SiteLaneCellModel, lane_cell>()
                .ForMember(entity => entity.site_id, options => options.MapFrom(model => model.SiteId))
                .ForMember(entity => entity.build_id, options => options.MapFrom(model => model.BuildId))
                .ForMember(entity => entity.layer, options => options.MapFrom(model => model.Layer))
                .ForMember(entity => entity.lane_id, options => options.MapFrom(model => model.LaneId))
                .ForMember(entity => entity.seq, options => options.MapFrom(model => model.Seq))
                .ForMember(entity => entity.cell_idx, options => options.MapFrom(model => model.CellIdx))
                .ReverseMap();

            // 7. resource_definition <-> SiteResourceModel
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

            // 8～18、20～23：内核行模型 ⇄ 实体的映射已删除（2026-12-09 合并两层映射，持久化直接使用实体；
            // 原映射经对拍证明是逐字段改名 + 读库标 UTC，见 outputs/ddd-evaluation/mapping-table.tsv 与 KernelEntityUtc）

            // 内核持久化表 <-> 模型（Kean.Domain.Kernel.Models.*Model，字段与实体同名，按名映射；读库时间先经 KernelEntityUtc.AsUtc 标 UTC 再映射）
            CreateMap<DeviceTaskModel, device_task>().ReverseMap();
            CreateMap<KernelJobModel, kernel_job>().ReverseMap();
            CreateMap<OutboxMsgModel, outbox_msg>().ReverseMap();
            CreateMap<KernelAuditModel, kernel_audit>().ReverseMap();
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
            // shk：【P0-A】移动请求账本 + 认领关闭 fence
            CreateMap<MoveRequestModel, move_request>().ReverseMap();
            CreateMap<ClaimFenceModel, claim_fence>().ReverseMap();
            CreateMap<WcsUserOpModel, wcs_user_op>().ReverseMap();

            // 19. rms_tasks -> BusinessTask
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
                    string.IsNullOrWhiteSpace(entity.job_id) ? null : entity.job_id.Trim()))
                .ForAllMembers(options => options.Ignore());
        }

        /// <summary>读库时间标为 UTC（内核时间字段按 UTC 存）</summary>
        private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
    }
}
