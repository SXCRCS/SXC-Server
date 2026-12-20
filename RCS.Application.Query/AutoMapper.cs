using AutoMapper;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using System;
using System.Linq;
using System.Linq.Expressions;

namespace Kean.Application.Query
{
    /// <summary>
    /// 模型映射配置
    /// </summary>
    public sealed class AutoMapper : Profile
    {
        /// <summary>
        /// 初始化 Kean.Application.Query.AutoMapper 类的新实例
        /// </summary>
        public AutoMapper()
        {
            CreateMap<T_SYS_SECURITY, Blacklist>()
                .ForMember(viewmodel => viewmodel.Address, options => options.MapFrom(entity => entity.SECURITY_VALUE))
                .ForMember(viewmodel => viewmodel.Timestamp, options => options.MapFrom(entity => entity.SECURITY_TIMESTAMP));

            CreateMap<T_SYS_MENU, Menu>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom(entity => entity.MENU_ID))
                .ForMember(viewmodel => viewmodel.Parent, options => options.MapFrom(entity => entity.MENU_PARENT_ID))
                .ForMember(viewmodel => viewmodel.Type, options => options.MapFrom(entity => entity.MENU_TYPE))
                .ForMember(viewmodel => viewmodel.Name, options => options.MapFrom(entity => entity.MENU_NAME))
                .ForMember(viewmodel => viewmodel.Parameter, options => options.MapFrom(entity => entity.MENU_PARAM))
                .ForMember(viewmodel => viewmodel.Icon, options => options.MapFrom(entity => entity.MENU_ICON))
                .ForMember(viewmodel => viewmodel.Media, options => options.MapFrom(entity => entity.MENU_MEDIA));

            CreateMap<T_SYS_ROLE, Role>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom(entity => entity.ROLE_ID))
                .ForMember(viewmodel => viewmodel.Name, options => options.MapFrom(entity => entity.ROLE_NAME))
                .ForMember(viewmodel => viewmodel.Remark, options => options.MapFrom(entity => entity.ROLE_REMARK));

            CreateMap<T_SYS_USER, User>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom(entity => entity.USER_ID))
                .ForMember(viewmodel => viewmodel.Name, options => options.MapFrom(entity => entity.USER_NAME))
                .ForMember(viewmodel => viewmodel.Account, options => options.MapFrom(entity => entity.USER_ACCOUNT))
                .ForMember(viewmodel => viewmodel.Avatar, options => options.MapFrom(entity => entity.USER_AVATAR));

            CreateMap<dynamic, Message>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom((entity, _) => entity.MESSAGE_ID))
                .ForMember(viewmodel => viewmodel.Time, options => options.MapFrom((entity, _) => entity.MESSAGE_TIME))
                .ForMember(viewmodel => viewmodel.Subject, options => options.MapFrom((entity, _) => entity.MESSAGE_SUBJECT))
                .ForMember(viewmodel => viewmodel.Content, options => options.MapFrom((entity, _) => entity.MESSAGE_CONTENT))
                .ForMember(viewmodel => viewmodel.Flag, options => options.MapFrom((entity, _) => entity.MESSAGE_FLAG))
                .ForMember(viewmodel => viewmodel.Source, options => options.MapFrom((entity, _) => new User { Id = entity.USER_ID, Name = entity.USER_NAME, Avatar = entity.USER_AVATAR }));

            CreateMap<dynamic, Log>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom((entity, _) => entity.LOG_ID))
                .ForMember(viewmodel => viewmodel.Time, options => options.MapFrom((entity, _) => entity.LOG_TIME))
                .ForMember(viewmodel => viewmodel.Message, options => options.MapFrom((entity, _) => entity.LOG_MSG))
                .ForMember(viewmodel => viewmodel.IpAddress, options => options.MapFrom((entity, _) => entity.LOG_IP))
                .ForMember(viewmodel => viewmodel.Request, options => options.MapFrom((entity, _) => entity.LOG_REQ))
                .ForMember(viewmodel => viewmodel.Data, options => options.MapFrom((entity, _) => entity.LOG_DATA))
                .ForMember(viewmodel => viewmodel.Operator, options => options.MapFrom((entity, _) => entity.USER_ID == null ? null : new User { Id = entity.USER_ID, Name = entity.USER_NAME, Avatar = entity.USER_AVATAR }));

            CreateMap<T_INF_HIS, Interface>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom(entity => entity.INF_ID))
                .ForMember(viewmodel => viewmodel.Type, options => options.MapFrom(entity => entity.INF_TYPE))
                .ForMember(viewmodel => viewmodel.Scope, options => options.MapFrom(entity => entity.INF_SCOPE))
                .ForMember(viewmodel => viewmodel.Function, options => options.MapFrom(entity => entity.INF_FUNC))
                .ForMember(viewmodel => viewmodel.Unique, options => options.MapFrom(entity => entity.INF_UNIQUE))
                .ForMember(viewmodel => viewmodel.Message, options => options.MapFrom(entity => entity.INF_MSG))
                .ForMember(viewmodel => viewmodel.Timestamp, options => options.MapFrom(entity => entity.INF_TIME))
                .ForMember(viewmodel => viewmodel.Logged, options => options.MapFrom(entity => entity.LOG_TIME))
                .ForMember(viewmodel => viewmodel.Index, options => options.MapFrom(entity => entity.EXEC_INDEX))
                .ForMember(viewmodel => viewmodel.Result, options => options.MapFrom(entity => entity.EXEC_RESULT))
                .ForMember(viewmodel => viewmodel.Remark, options => options.MapFrom(entity => entity.EXEC_REMARK));

            CreateMap<T_DEVICE_MAIN, Device>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom(entity => entity.DEVICE_ID))
                .ForMember(viewmodel => viewmodel.Type, options => options.MapFrom(entity => entity.DEVICE_TYPE))
                .ForMember(viewmodel => viewmodel.Driver, options => options.MapFrom(entity => entity.DEVICE_DRIVER))
                .ForMember(viewmodel => viewmodel.Parameter, options => options.MapFrom(entity => entity.DEVICE_PARAMS))
                .ForMember(viewmodel => viewmodel.Routes, options => options.MapFrom(entity => entity.DEVICE_ROUTES))
                .ForMember(viewmodel => viewmodel.Capacity, options => options.MapFrom(entity => entity.DEVICE_CAPACITY))
                .ForMember(viewmodel => viewmodel.Loaded, options => options.MapFrom(entity => entity.DEVICE_LOADED))
                .ForMember(viewmodel => viewmodel.State, options => options.MapFrom(entity => entity.DEVICE_STATUS))
                .ForMember(viewmodel => viewmodel.Error, options => options.MapFrom(entity => entity.DEVICE_ERROR))
                .ForMember(viewmodel => viewmodel.Instruction, options => options.MapFrom(entity => entity.DEVICE_TASK))
                .ForMember(viewmodel => viewmodel.Locked, options => options.MapFrom(entity => entity.DEVICE_LOCK))
                .ForMember(viewmodel => viewmodel.Data, options => options.MapFrom(entity => entity.DEVICE_DATA))
                .ForMember(viewmodel => viewmodel.Enabled, options => options.MapFrom(entity => entity.DEVICE_FLAG))
                .ForMember(viewmodel => viewmodel.Timestamp, options => options.MapFrom(entity => entity.DEVICE_STATUS_TIME));

            CreateMap<T_DEVICE_TASK, Instruction>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom(entity => entity.TASK_ID))
                .ForMember(viewmodel => viewmodel.Task, options => options.MapFrom(entity => entity.TASK_GROUP))
                .ForMember(viewmodel => viewmodel.Barcode, options => options.MapFrom(entity => entity.TASK_BARCODE))
                .ForMember(viewmodel => viewmodel.Priority, options => options.MapFrom(entity => entity.TASK_LEVEL))
                .ForMember(viewmodel => viewmodel.Index, options => options.MapFrom(entity => entity.TASK_ORDER))
                .ForMember(viewmodel => viewmodel.Type, options => options.MapFrom(entity => entity.TASK_TYPE))
                .ForMember(viewmodel => viewmodel.Original, options => options.MapFrom(entity => entity.TASK_START))
                .ForMember(viewmodel => viewmodel.OriginalDevice, options => options.MapFrom(entity => entity.TASK_START_DEVICE))
                .ForMember(viewmodel => viewmodel.OriginalCoordinate, options => options.MapFrom(entity => entity.TASK_START_COORD))
                .ForMember(viewmodel => viewmodel.Destination, options => options.MapFrom(entity => entity.TASK_END))
                .ForMember(viewmodel => viewmodel.DestinationDevice, options => options.MapFrom(entity => entity.TASK_END_DEVICE))
                .ForMember(viewmodel => viewmodel.DestinationCoordinate, options => options.MapFrom(entity => entity.TASK_END_COORD))
                .ForMember(viewmodel => viewmodel.Parameters, options => options.MapFrom(entity => entity.TASK_PARAMS))
                .ForMember(viewmodel => viewmodel.Route, options => options.MapFrom(entity => entity.TASK_ROUTE))
                .ForMember(viewmodel => viewmodel.Number, options => options.MapFrom(entity => entity.TASK_NUMBER))
                .ForMember(viewmodel => viewmodel.State, options => options.MapFrom(entity => entity.TASK_STATUS))
                .ForMember(viewmodel => viewmodel.Error, options => options.MapFrom(entity => entity.TASK_ERROR))
                .ForMember(viewmodel => viewmodel.GeneratedTime, options => options.MapFrom(entity => entity.TASK_TIME))
                .ForMember(viewmodel => viewmodel.StartedTime, options => options.MapFrom(entity => entity.START_TIME))
                .ForMember(viewmodel => viewmodel.CompletedTime, options => options.MapFrom(entity => entity.END_TIME))
                .ForMember(viewmodel => viewmodel.CurrenLocation, options => options.MapFrom(entity => entity.CURRENT_LOCATION))
                .ForMember(viewmodel => viewmodel.CreateTime, options => options.MapFrom(entity => entity.CREATE_TIME))
                .ForMember(viewmodel => viewmodel.UpdateTime, options => options.MapFrom(entity => entity.UPDATE_TIME))
                .ForMember(viewmodel => viewmodel.SendCount, options => options.MapFrom(entity => entity.SEND_COUNT))
                .ForMember(viewmodel => viewmodel.Remark, options => options.MapFrom(entity => entity.REMARK));

            // 设备任务历史与实时表列相同，查询时统一按 device_task 处理
            CreateMap<device_task_his, device_task>();

            CreateMap<T_DEVICE_ERROR, Error>()
                .ForMember(viewmodel => viewmodel.Id, options => options.MapFrom(entity => entity.ERROR_ID))
                .ForMember(viewmodel => viewmodel.Device, options => options.MapFrom(entity => entity.ERROR_DEVICE))
                .ForMember(viewmodel => viewmodel.Code, options => options.MapFrom(entity => entity.ERROR_CODE))
                .ForMember(viewmodel => viewmodel.StartTime, options => options.MapFrom(entity => entity.ERROR_START))
                .ForMember(viewmodel => viewmodel.EndTime, options => options.MapFrom(entity => entity.ERROR_END))
                .ForMember(viewmodel => viewmodel.Duration, options => options.MapFrom(entity => entity.ERROR_DURATION));


            //四向车大任务视图
            CreateMap<RCS_RMS_TASK, RmsTask>()
               .ForMember(viewmodel => viewmodel.TaskNo ,options => options.MapFrom(entity => entity.Task_no))
               .ForMember(viewmodel => viewmodel.RelativeTaskNo, options => options.MapFrom(entity => entity.Relative_task_no))
               .ForMember(viewmodel => viewmodel.taskKind, options => options.MapFrom(entity => entity.task_kind))
               .ForMember(viewmodel => viewmodel.taskLevel, options => options.MapFrom(entity => entity.task_level))
               .ForMember(viewmodel => viewmodel.startDevice, options => options.MapFrom(entity => entity.Start_Device))
               .ForMember(viewmodel => viewmodel.startCell, options => options.MapFrom(entity => entity.Start_cell))
               .ForMember(viewmodel => viewmodel.endDevice, options => options.MapFrom(entity => entity.End_Device))
               .ForMember(viewmodel => viewmodel.endCell, options => options.MapFrom(entity => entity.End_Cell))
               .ForMember(viewmodel => viewmodel.rmsNo, options => options.MapFrom(entity => entity.Rms_no))
               .ForMember(viewmodel => viewmodel.status, options => options.MapFrom(entity => entity.status))
               .ForMember(viewmodel => viewmodel.currentCell, options => options.MapFrom(entity => entity.current_cell))
               .ForMember(viewmodel => viewmodel.remark, options => options.MapFrom(entity => entity.remark))
               .ForMember(viewmodel => viewmodel.palletBarcode, options => options.MapFrom(entity => entity.pallet_barcode))
               .ForMember(viewmodel => viewmodel.origin_pallet_barcode, options => options.MapFrom(entity => entity.origin_pallet_barcode))
               .ForMember(viewmodel => viewmodel.battey, options => options.MapFrom(entity => entity.battey))
               .ForMember(viewmodel => viewmodel.auto, options => options.MapFrom(entity => entity.auto))
               .ForMember(viewmodel => viewmodel.hand_status, options => options.MapFrom(entity => entity.hand_status))
               .ForMember(viewmodel => viewmodel.currentLayer, options => options.MapFrom(entity => entity.current_layer))
               .ForMember(viewmodel => viewmodel.brBack, options => options.MapFrom(entity => entity.br_back))
               .ForMember(viewmodel => viewmodel.createTime, options => options.MapFrom(entity => entity.create_time))
               .ForMember(viewmodel => viewmodel.startTime, options => options.MapFrom(entity => entity.start_time))
               .ForMember(viewmodel => viewmodel.updateTime, options => options.MapFrom(entity => entity.update_time))
               .ForMember(viewmodel => viewmodel.startZ, options => options.MapFrom(entity => entity.Start_Z))
               .ForMember(viewmodel => viewmodel.endZ, options => options.MapFrom(entity => entity.End_Z))
               .ForMember(viewmodel => viewmodel.errorSplitStatus, options => options.MapFrom(entity => entity.Error_SplitStatus))
               .ForMember(viewmodel => viewmodel.cannelVehical, options => options.MapFrom(entity => entity.CannelVehical))
               .ForMember(viewmodel => viewmodel.rmsStatus, options => options.MapFrom(entity => entity.rms_status))
               .ForMember(viewmodel => viewmodel.Instructions_status, options => options.MapFrom(entity => entity.instructions_status));




            CreateMap<RCS_WCSCELL, V_WCSCELL>()
                .ForMember(viewmodel => viewmodel.cellId, options => options.MapFrom(entity => entity.cell_Id))
                .ForMember(viewmodel => viewmodel.cellCode, options => options.MapFrom(entity => entity.cell_code))
                .ForMember(viewmodel => viewmodel.cellCodeWms, options => options.MapFrom(entity => entity.cell_code_wms))
                .ForMember(viewmodel => viewmodel.cellCodeRms, options => options.MapFrom(entity => entity.cell_code_rms))
                .ForMember(viewmodel => viewmodel.xSeer, options => options.MapFrom(entity => entity.x_seer))
                .ForMember(viewmodel => viewmodel.ySeer, options => options.MapFrom(entity => entity.y_seer))
                .ForMember(viewmodel => viewmodel.cellType, options => options.MapFrom(entity => entity.cell_type))
                .ForMember(viewmodel => viewmodel.cellStatus, options => options.MapFrom(entity => entity.cell_status))
                .ForMember(viewmodel => viewmodel.runStatusRms, options => options.MapFrom(entity => entity.run_status_rms))
                .ForMember(viewmodel => viewmodel.GuidNew, options => options.MapFrom(entity => entity.GuidNew))
                .ForMember(viewmodel => viewmodel.pallet_barcode, options => options.MapFrom(entity => entity.pallet_barcode))
                ;

            CreateMap<ForbiddenVehicles, V_DictData>()
            .ForMember(viewmodel => viewmodel.dictTypeId, options => options.MapFrom(entity => entity.dict_type_id))
            .ForMember(viewmodel => viewmodel.Value, options => options.MapFrom(entity => entity.value))
            .ForMember(viewmodel => viewmodel.Code, options => options.MapFrom(entity => entity.code));



            CreateMap<RCS_INSTRUCTIONS_TASK, V_RCSInstruction>()
           .ForMember(viewmodel => viewmodel.TaskNo, options => options.MapFrom(entity => entity.Task_no))
           .ForMember(viewmodel => viewmodel.RelativeTaskNo, options => options.MapFrom(entity => entity.Relative_task_no))
           .ForMember(viewmodel => viewmodel.CommandType, options => options.MapFrom(entity => entity.CommandType))
           .ForMember(viewmodel => viewmodel.taskTind, options => options.MapFrom(entity => entity.task_kind))
           .ForMember(viewmodel => viewmodel.devicecCmmandIndex, options => options.MapFrom(entity => entity.device_command_index))
           .ForMember(viewmodel => viewmodel.Status, options => options.MapFrom(entity => entity.status))
           .ForMember(viewmodel => viewmodel.instructionsLevel, options => options.MapFrom(entity => entity.instructions_level))
           .ForMember(viewmodel => viewmodel.rmsNo, options => options.MapFrom(entity => entity.rms_no))
           .ForMember(viewmodel => viewmodel.Remark, options => options.MapFrom(entity => entity.remark))
           .ForMember(viewmodel => viewmodel.startCell, options => options.MapFrom(entity => entity.Start_cell))
           .ForMember(viewmodel => viewmodel.endCell, options => options.MapFrom(entity => entity.End_Cell))
           .ForMember(viewmodel => viewmodel.lockedCell, options => options.MapFrom(entity => entity.locked_cell))
           .ForMember(viewmodel => viewmodel.currentCell, options => options.MapFrom(entity => entity.current_cell))
           .ForMember(viewmodel => viewmodel.orderIndex, options => options.MapFrom(entity => entity.orderIndex))
           .ForMember(viewmodel => viewmodel.instructionsNoSend, options => options.MapFrom(entity => entity.instructions_no_send))
           .ForMember(viewmodel => viewmodel.sendCount, options => options.MapFrom(entity => entity.send_count))
           .ForMember(viewmodel => viewmodel.palletBarcode, options => options.MapFrom(entity => entity.pallet_barcode))
           //.ForMember(viewmodel => viewmodel.originPalletBarcode, options => options.MapFrom(entity => entity.origin_pallet_barcode))
           .ForMember(viewmodel => viewmodel.createTime, options => options.MapFrom(entity => entity.create_time))
           .ForMember(viewmodel => viewmodel.sendTime, options => options.MapFrom(entity => entity.send_time))
           .ForMember(viewmodel => viewmodel.cacheEndCell, options => options.MapFrom(entity => entity.Cache_end_cell))
           .ForMember(viewmodel => viewmodel.cacheLockedCell, options => options.MapFrom(entity => entity.Cache_locked_cell))
           .ForMember(viewmodel => viewmodel.moreThan20, options => options.MapFrom(entity => entity.MoreThan20))
           .ForMember(viewmodel => viewmodel.realCell, options => options.MapFrom(entity => entity.real_cell))
           .ForMember(viewmodel => viewmodel.PLCTaskNo, options => options.MapFrom(entity => entity.PLCTaskNo))
           .ForMember(viewmodel => viewmodel.lastEndCell, options => options.MapFrom(entity => entity.LastEndCell));



            CreateMap<V_IO_CONTROL, VIOControl>()
           .ForMember(viewmodel => viewmodel.controlID, options => options.MapFrom(entity => entity.CONTROL_ID))
           //.ForMember(viewmodel => viewmodel.groupId, options => options.MapFrom(entity => entity.RELATIVE_CONTROL_ID))
           .ForMember(viewmodel => viewmodel.barcode, options => options.MapFrom(entity => entity.STOCK_BARCODE))
           .ForMember(viewmodel => viewmodel.type, options => options.MapFrom(entity => entity.CONTROL_TASK_TYPE))
           .ForMember(viewmodel => viewmodel.taskLevel, options => options.MapFrom(entity => entity.CONTROL_TASK_LEVEL))
           .ForMember(viewmodel => viewmodel.startCode, options => options.MapFrom(entity => entity.START_DEVICE_CODE))
           .ForMember(viewmodel => viewmodel.endCode, options => options.MapFrom(entity => entity.END_DEVICE_CODE))
           .ForMember(viewmodel => viewmodel.status, options => options.MapFrom(entity => entity.CONTROL_STATUS))
           .ForMember(viewmodel => viewmodel.errorText, options => options.MapFrom(entity => entity.ERROR_TEXT))
           .ForMember(viewmodel => viewmodel.beginTime, options => options.MapFrom(entity => entity.CONTROL_BEGIN_TIME))
           .ForMember(viewmodel => viewmodel.endTime, options => options.MapFrom(entity => entity.CONTROL_END_TIME))
           .ForMember(viewmodel => viewmodel.remark, options => options.MapFrom(entity => entity.CONTROL_REMARK))
           .ForMember(viewmodel => viewmodel.goodsBrarcode, options => options.MapFrom(entity => entity.GOODS_BARCODE))
           .ForMember(viewmodel => viewmodel.controlBatch, options => options.MapFrom(entity => entity.CONTROL_BATCH))
           .ForMember(viewmodel => viewmodel.materialName, options => options.MapFrom(entity => entity.MATERIALNAME))
           .ForMember(viewmodel => viewmodel.interface1, options => options.MapFrom(entity => entity.INTERFACE1));



      CreateMap<rms_tasks_his, RmsTaskHis>()
       .ForMember(viewmodel => viewmodel.TaskNo, options => options.MapFrom(entity => entity.Task_no))
       .ForMember(viewmodel => viewmodel.RelativeTaskNo, options => options.MapFrom(entity => entity.Relative_task_no))
       .ForMember(viewmodel => viewmodel.TaskKind, options => options.MapFrom(entity => entity.task_kind))
       .ForMember(viewmodel => viewmodel.TaskLevel, options => options.MapFrom(entity => entity.task_level))
       .ForMember(viewmodel => viewmodel.StartDevice, options => options.MapFrom(entity => entity.Start_Device))
       .ForMember(viewmodel => viewmodel.StartCell, options => options.MapFrom(entity => entity.Start_cell))
       .ForMember(viewmodel => viewmodel.EndDevice, options => options.MapFrom(entity => entity.End_Device))
       .ForMember(viewmodel => viewmodel.EndCell, options => options.MapFrom(entity => entity.End_Cell))
       .ForMember(viewmodel => viewmodel.CurrentCell, options => options.MapFrom(entity => entity.Current_Cell))
       .ForMember(viewmodel => viewmodel.RmsNo, options => options.MapFrom(entity => entity.Rms_no))
       .ForMember(viewmodel => viewmodel.PalletBarcode, options => options.MapFrom(entity => entity.pallet_barcode))
       .ForMember(viewmodel => viewmodel.OriginPalletBarcode, options => options.MapFrom(entity => entity.origin_pallet_barcode))
       .ForMember(viewmodel => viewmodel.Status, options => options.MapFrom(entity => entity.status))
       .ForMember(viewmodel => viewmodel.Remark, options => options.MapFrom(entity => entity.remark))
       .ForMember(viewmodel => viewmodel.JobId, options => options.MapFrom(entity => entity.job_id))
       .ForMember(viewmodel => viewmodel.CreateTime, options => options.MapFrom(entity => entity.create_time))
       .ForMember(viewmodel => viewmodel.StartTime, options => options.MapFrom(entity => entity.start_time))
       .ForMember(viewmodel => viewmodel.EndTime, options => options.MapFrom(entity => entity.end_time))
       .ForMember(viewmodel => viewmodel.UpdateTime, options => options.MapFrom(entity => entity.update_time));

      CreateMap<IO_CONTROL_APPLY_HIS, VIOControlApplyHis>()
       .ForMember(viewmodel => viewmodel.applyId, options => options.MapFrom(entity => entity.CONTROL_APPLY_ID))
       .ForMember(viewmodel => viewmodel.createTime, options => options.MapFrom(entity => entity.CREATE_TIME))
       .ForMember(viewmodel => viewmodel.device, options => options.MapFrom(entity => entity.DEVICE_CODE))
       .ForMember(viewmodel => viewmodel.barcode, options => options.MapFrom(entity => entity.STOCK_BARCODE))
       .ForMember(viewmodel => viewmodel.type, options => options.MapFrom(entity => entity.CONTROL_APPLY_TYPE))
       .ForMember(viewmodel => viewmodel.warehouse, options => options.MapFrom(entity => entity.WAREHOUSE_CODE))
       .ForMember(viewmodel => viewmodel.weight, options => options.MapFrom(entity => entity.CONTROL_APPLY_PARA01))
       .ForMember(viewmodel => viewmodel.size, options => options.MapFrom(entity => entity.CONTROL_APPLY_PARA02));

      CreateMap<V_IO_CONTROL_HIS, VIOControlHis>()
       .ForMember(viewmodel => viewmodel.controlID, options => options.MapFrom(entity => entity.CONTROL_ID))
       .ForMember(viewmodel => viewmodel.barcode, options => options.MapFrom(entity => entity.STOCK_BARCODE))
       .ForMember(viewmodel => viewmodel.type, options => options.MapFrom(entity => entity.CONTROL_TASK_TYPE))
       .ForMember(viewmodel => viewmodel.taskLevel, options => options.MapFrom(entity => entity.CONTROL_TASK_LEVEL))
       .ForMember(viewmodel => viewmodel.startCode, options => options.MapFrom(entity => entity.START_DEVICE_CODE))
       .ForMember(viewmodel => viewmodel.endCode, options => options.MapFrom(entity => entity.END_DEVICE_CODE))
       .ForMember(viewmodel => viewmodel.status, options => options.MapFrom(entity => entity.CONTROL_STATUS))
       .ForMember(viewmodel => viewmodel.errorText, options => options.MapFrom(entity => entity.ERROR_TEXT))
       .ForMember(viewmodel => viewmodel.beginTime, options => options.MapFrom(entity => entity.CONTROL_BEGIN_TIME))
       .ForMember(viewmodel => viewmodel.endTime, options => options.MapFrom(entity => entity.CONTROL_END_TIME))
       .ForMember(viewmodel => viewmodel.remark, options => options.MapFrom(entity => entity.CONTROL_REMARK))
       .ForMember(viewmodel => viewmodel.interface1, options => options.MapFrom(entity => entity.INTERFACE1))
       .ForMember(viewmodel => viewmodel.goodsBrarcode, options => options.MapFrom(entity => entity.GOODS_BARCODE))
       .ForMember(viewmodel => viewmodel.controlBatch, options => options.MapFrom(entity => entity.CONTROL_BATCH))
       .ForMember(viewmodel => viewmodel.materialName, options => options.MapFrom(entity => entity.MATERIALNAME))
       .ForMember(viewmodel => viewmodel.interface2, options => options.MapFrom(entity => entity.INTERFACE2));





            CreateMap<V_Vehicle, Vehicles>()
          .ForMember(viewmodel => viewmodel.rmsId, options => options.MapFrom(entity => entity.rms_id))
          .ForMember(viewmodel => viewmodel.currentCell, options => options.MapFrom(entity => entity.current_cell))
          .ForMember(viewmodel => viewmodel.realCell, options => options.MapFrom(entity => entity.real_cell))
          .ForMember(viewmodel => viewmodel.Auto, options => options.MapFrom(entity => entity.auto))
          .ForMember(viewmodel => viewmodel.handStatus, options => options.MapFrom(entity => entity.hand_status))
          .ForMember(viewmodel => viewmodel.Battey, options => options.MapFrom(entity => entity.battey))
          .ForMember(viewmodel => viewmodel.Batteing, options => options.MapFrom(entity => entity.batteing))
          .ForMember(viewmodel => viewmodel.rmsIp, options => options.MapFrom(entity => entity.rms_ip))
          .ForMember(viewmodel => viewmodel.Port, options => options.MapFrom(entity => entity.port))
          .ForMember(viewmodel => viewmodel.rmsStatus, options => options.MapFrom(entity => entity.rms_status))
          .ForMember(viewmodel => viewmodel.currentLayer, options => options.MapFrom(entity => entity.current_layer))
          .ForMember(viewmodel => viewmodel.Connected, options => options.MapFrom(entity => entity.connected))
          .ForMember(viewmodel => viewmodel.taskNo, options => options.MapFrom(entity => entity.task_no));



            CreateMap<T_DEVICE_ROUTE, VRote>()
         .ForMember(viewmodel => viewmodel.ID, options => options.MapFrom(entity => entity.ROUTE_ID))
         .ForMember(viewmodel => viewmodel.start, options => options.MapFrom(entity => entity.ROUTE_START))
         .ForMember(viewmodel => viewmodel.end, options => options.MapFrom(entity => entity.ROUTE_END))
         .ForMember(viewmodel => viewmodel.flag, options => options.MapFrom(entity => entity.ROUTE_FLAG))
         .ForMember(viewmodel => viewmodel.Time, options => options.MapFrom(entity => entity.UPDATE_TIME));









        }
    }

    /// <summary>
    /// AutoMapper 扩展方法
    /// </summary>
    internal static class AutoMapperExtension
    {
        /// <summary>
        /// 获取映射表达式
        /// </summary>
        /// <typeparam name="TSource">源类型</typeparam>
        /// <typeparam name="TDestination">目标类型</typeparam>
        /// <param name="mapper">映射</param>
        /// <param name="property">属性</param>
        /// <returns>Lambda 表达式</returns>
        internal static Expression<Func<TSource, object>> GetPropertyMapExpression<TSource, TDestination>(this IMapper mapper, string property)
        {
            if (mapper.ConfigurationProvider is global::AutoMapper.Internal.IGlobalConfiguration configuration)
            {
                var map = configuration.FindTypeMapFor<TSource, TDestination>().PropertyMaps.FirstOrDefault(p => p.DestinationName.Equals(property, StringComparison.OrdinalIgnoreCase));
                if (map?.CustomMapExpression != null)
                {
                    return Expression.Lambda<Func<TSource, object>>(Expression.Convert(map.CustomMapExpression.Body, typeof(object)), map.CustomMapExpression.Parameters);
                }
            }
            return null;
        }
    }
}
