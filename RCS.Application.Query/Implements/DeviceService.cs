using AutoMapper;
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using Kean.Infrastructure.NoSql.Redis;
using Mysqlx.Crud;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static Google.Protobuf.WellKnownTypes.Field.Types;


namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 设备信息查询服务实现
    /// </summary>
    public sealed class DeviceService(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        IWmsDb wmsDb        // WMS 库（只读 IO_CONTROL，历史都在本地库）
    ) : IDeviceService
    {
        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetDeviceCount 方法
         */
        public async Task<int> GetDeviceCount(string id, string type, string state)
        {
            return DeviceListView.Filter(await LoadDevices(), id, type, state).Count();
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetDeviceList 方法
         */
        public async Task<IEnumerable<Device>> GetDeviceList(string id, string type, string state, string sort, int? offset, int? limit)
        {
            return DeviceListView.SortAndPage(DeviceListView.Filter(await LoadDevices(), id, type, state), sort, offset, limit).ToList();
        }

        /*
         * 全部设备：T_DEVICE_MAIN + 四向车实时状态（rms_vehicles）。一百多行，直接取回内存里拼
         */
        private async Task<List<Device>> LoadDevices()
        {
            var devices = mapper.Map<List<Device>>(await database.From<T_DEVICE_MAIN>().Lock(Infrastructure.Database.Lock.NoLock).Select());
            var vehicles = await database.From<rms_vehicles>().Lock(Infrastructure.Database.Lock.NoLock).Select();
            return [.. DeviceListView.Compose(devices, vehicles)];
        }

        /// <summary>
        /// 获取四向车小任务
        /// </summary>
        /// <param name="TaskNo"></param>
        /// <param name="RelativeTaskNo"></param>
        /// <param name="rmsNo"></param>
        /// <param name="startCell"></param>
        /// <param name="endCell"></param>
        /// <param name="palletBarcode"></param>
        /// <param name="originPalletBarcode"></param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        public async Task<IEnumerable<V_RCSInstruction>> GetRMSinstrList(long? TaskNo, long? RelativeTaskNo, int? rmsNo, string startCell, string endCell,
          string palletBarcode, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<V_RCSInstruction>>(await GetRmsInstrSchema(TaskNo,  RelativeTaskNo, rmsNo, startCell, endCell,palletBarcode)
                    .Sort<RCS_INSTRUCTIONS_TASK, V_RCSInstruction>(sort, mapper)
                    .Page(offset, limit)
                    .Select());
        }

        public async Task<IEnumerable<VRote>> GetRoutesList(int? ID, string start, string end, bool? flag, DateTime? Time, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<VRote>>(await GetRouteSchema(ID, start, end, flag)
                    .Sort<T_DEVICE_ROUTE, VRote>(sort, mapper)
                    .Page(offset, limit)
                    .Select());
        }







        public async Task<IEnumerable<VIOControl>> GetControlList(int? id, string barcode, int? type, string startDeviceCode, string endDeviceCode, int? status, bool open, string error, DateTime? beginTimeFrom, DateTime? beginTimeTo, DateTime? endTimeFrom, DateTime? endTimeTo, string remark, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<VIOControl>>(await GetControlSchema(id, barcode, type, startDeviceCode, endDeviceCode, status, open, error, beginTimeFrom, beginTimeTo, remark)
                .Sort<IO_CONTROL, VIOControl>(sort, mapper)
                .Page(offset, limit)
                .Select());
        }

        //GetControlHisList
        public async Task<IEnumerable<VIOControlHis>> GetControlHisList(int? id, string barcode, int? type, string startDeviceCode, string endDeviceCode, int? status, string error, DateTime? beginTimeFrom, DateTime? beginTimeTo, DateTime? endTimeFrom, DateTime? endTimeTo, string remark, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<VIOControlHis>>(await GetControlHisSchema(id, barcode, type, startDeviceCode, endDeviceCode, status, error, beginTimeFrom, beginTimeTo, remark)
                .Sort<V_IO_CONTROL_HIS, VIOControlHis>(sort, mapper)
                .Page(offset, limit)
                .Select());
        }


        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetApplyHisList 方法
         */
        public async Task<IEnumerable<VIOControlApplyHis>> GetApplyHisList(string barcode, string device, string date, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<VIOControlApplyHis>>(await GetApplyHisSchema(barcode, device, date)
                .Sort<IO_CONTROL_APPLY_HIS, VIOControlApplyHis>(sort ?? "~createTime", mapper)
                .Page(offset, limit)
                .Select());
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetApplyHisCount 方法
         */
        public async Task<int> GetApplyHisCount(string barcode, string device, string date)
        {
            return (int)(await GetApplyHisSchema(barcode, device, date)
                .Single(g => new { Count = Function.Count(g.CONTROL_APPLY_ID) }))
                .Count;
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetScannerLastApply 方法
         */
        public async Task<VIOControlApplyHis> GetScannerLastApply(string id)
        {
            var scanner = await database.From<T_DEVICE_MAIN>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(d => d.DEVICE_ID == id && d.DEVICE_TYPE == "Scanner")
                .Single();
            if (scanner == null)
            {
                return null;
            }
            // 申请里记的是扫码器对应的输送机站台
            var conveyor = JObject.Parse(scanner.DEVICE_PARAMS).Value<string>("conveyor");
            return (await GetApplyHisList(null, conveyor, null, null, 0, 1)).FirstOrDefault();
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetLogicGoods 方法
         */
        public async Task<bool?> GetLogicGoods(string id)
        {
            var cells = (await database.From<WCS_CELL>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(c => c.cell_code_wms == id)
                .Select()).ToList();
            return cells.Count == 0 ? null : cells.Any(c => c.is_delete == true);
        }

        /*
         * 组织 GetApplyHis 相关方法的条件
         */
        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetRmsTaskHisList 方法
         */
        public async Task<IEnumerable<RmsTaskHis>> GetRmsTaskHisList(long? taskNo, long? relativeTaskNo, int? kind, int? rmsNo, string barcode, DateTime? endTimeFrom, DateTime? endTimeTo, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<RmsTaskHis>>(await GetRmsTaskHisSchema(taskNo, relativeTaskNo, kind, rmsNo, barcode, endTimeFrom, endTimeTo)
                .Sort<rms_tasks_his, RmsTaskHis>(sort ?? "~endTime", mapper)
                .Page(offset, limit)
                .Select());
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetRmsTaskHisCount 方法
         */
        public async Task<int> GetRmsTaskHisCount(long? taskNo, long? relativeTaskNo, int? kind, int? rmsNo, string barcode, DateTime? endTimeFrom, DateTime? endTimeTo)
        {
            return (int)(await GetRmsTaskHisSchema(taskNo, relativeTaskNo, kind, rmsNo, barcode, endTimeFrom, endTimeTo)
                .Single(h => new { Count = Function.Count(h.Task_id) }))
                .Count;
        }

        private ISchema<rms_tasks_his> GetRmsTaskHisSchema(long? taskNo, long? relativeTaskNo, int? kind, int? rmsNo, string barcode, DateTime? endTimeFrom, DateTime? endTimeTo)
        {
            var schema = database.From<rms_tasks_his>().Lock(Infrastructure.Database.Lock.NoLock);
            if (taskNo.HasValue)
            {
                schema = schema.Where(h => h.Task_no == taskNo.Value);
            }
            if (relativeTaskNo.HasValue)
            {
                schema = schema.Where(h => h.Relative_task_no == relativeTaskNo.Value);
            }
            if (kind.HasValue)
            {
                schema = schema.Where(h => h.task_kind == kind.Value);
            }
            if (rmsNo.HasValue)
            {
                schema = schema.Where(h => h.Rms_no == rmsNo.Value);
            }
            if (barcode != null)
            {
                schema = schema.Where(h => h.pallet_barcode.Contains(barcode));
            }
            if (endTimeFrom.HasValue)
            {
                schema = schema.Where(h => h.end_time >= endTimeFrom.Value);
            }
            if (endTimeTo.HasValue)
            {
                schema = schema.Where(h => h.end_time < endTimeTo.Value);
            }
            return schema;
        }

        private ISchema<IO_CONTROL_APPLY_HIS> GetApplyHisSchema(string barcode, string device, string date)
        {
            var schema = database.From<IO_CONTROL_APPLY_HIS>().Lock(Infrastructure.Database.Lock.NoLock);
            if (barcode != null)
            {
                schema = schema.Where(a => a.STOCK_BARCODE.Contains(barcode));
            }
            if (device != null)
            {
                schema = schema.Where(a => a.DEVICE_CODE == device);
            }
            if (date != null)
            {
                schema = schema.Where(a => a.CREATE_TIME.StartsWith(date));
            }
            return schema;
        }

        public async Task<int> GetControlCount(int? id,  string barcode, int? type,  string startDeviceCode,  string endDeviceCode,  int? status, bool open, string error, DateTime? beginTimeFrom, DateTime? beginTimeTo, DateTime? endTimeFrom, DateTime? endTimeTo, string remark, string sort, int? offset, int? limit)
        {
            return (int)(await GetControlSchema(id, barcode, type, startDeviceCode, endDeviceCode, status, open, error, beginTimeFrom, beginTimeTo, remark)
                .Single(g => new { Count = Function.Count(g.CONTROL_ID) }))
                .Count;
        }

        //GetControlHisCount
        public async Task<int> GetControlHisCount(int? id, string barcode, int? type, string startDeviceCode, string endDeviceCode, int? status, string error, DateTime? beginTimeFrom, DateTime? beginTimeTo, DateTime? endTimeFrom, DateTime? endTimeTo, string remark, string sort, int? offset, int? limit)
        {
            return (int)(await GetControlHisSchema(id, barcode, type, startDeviceCode, endDeviceCode, status, error, beginTimeFrom, beginTimeTo, remark)
                .Single(g => new { Count = Function.Count(g.CONTROL_ID) }))
                .Count;
        }

        /// <summary>
        /// 取出小任务  
        /// Update KUn 6.0 前端界面查询使用  增加防止死锁
        /// </summary>
        /// <returns></returns>
        public async Task<IEnumerable<RCS_INSTRUCTIONS_TASK>> GetRMSinstrSendTaskNo(int intInstructionSend)
        {
            return mapper.Map<IEnumerable<RCS_INSTRUCTIONS_TASK>>(await database.From<RCS_INSTRUCTIONS_TASK>().Lock(Infrastructure.Database.Lock.NoLock).Where(a => a.instructions_no_send == intInstructionSend).Select());
        }






        public async Task<int> GetRmsInstrCount(long? TaskNo, long? RelativeTaskNo, int? rmsNo, string startCell, string endCell,
            string palletBarcode)
        {
            return (int)(await GetRmsInstrSchema(TaskNo, RelativeTaskNo, rmsNo, startCell, endCell, palletBarcode)
                   .Single(i => new { Count = Function.Count(i.Task_no) }))
                   .Count;
        }


        public async Task<int> GetRouteCount(int? ID, string start, string end, bool? flag)
        {

            return (int)(await GetRouteSchema( ID,  start,  end,  flag)
                      .Single(i => new { Count = Function.Count(i.ROUTE_ID) }))
                      .Count;

        }



        /// <summary>
        /// 货位视图 监控界面取有货无货
        /// </summary>
        /// <returns></returns>

        public async Task<JArray> GetCellStatusList()
        {
            var array = new JArray();
            foreach (var item in await database.From<RCS_WCSCELL>().Lock(Infrastructure.Database.Lock.NoLock).Select())
            {
                array.Add(new JObject { ["id"] = item.cell_code, ["loaded"] = item.cell_status == 1 });
            }
            return array;
                  

        }


        public async Task<string> GetCellBarcodeList(string cellCode)
        {
            var barcode = "-";
            var a = await database.From<RCS_WCSCELL>().Lock(Infrastructure.Database.Lock.NoLock).Where(a => a.cell_code == cellCode).Select();
            if (a != null)
            {
                barcode = a.FirstOrDefault().pallet_barcode ?? "-";
            }
            var b = new JObject { ["barcode"] = barcode };
            return b.ToString();
        
        }






        public async Task<string> GetForbiddenVehicleList()
        {
            //var array = new JArray();
            var forbiddenV =  await database.From<ForbiddenVehicles>().Where(a => a.code == "一键禁用").Single();
            if (forbiddenV !=null)
            {
                return forbiddenV.value;
            }
            else
            {
                return "0";
            }
          

        }


        private ISchema<T_DEVICE_ROUTE> GetRouteSchema(int? ID,string start,string end, bool? flag)
        {

            var schema = database.From<T_DEVICE_ROUTE>();
            if (ID != null && ID != 0)
            {
                schema = schema.Where(d => d.ROUTE_ID == ID);
            }
            if (start != null)
            {
                schema = schema.Where(d => d.ROUTE_START == start);
            }
            if (end != null)
            {
                schema = schema.Where(d => d.ROUTE_END == end);
            }
            if (flag != null)
            {
                schema = schema.Where(d => d.ROUTE_FLAG == flag);
            }
            return schema;

        }



        private ISchema<RCS_INSTRUCTIONS_TASK> GetRmsInstrSchema(long? TaskNo, long? RelativeTaskNo, int? rmsNo, string startCell, string endCell,
            string palletBarcode)
        {
            var schema = database.From<RCS_INSTRUCTIONS_TASK>().Lock(Infrastructure.Database.Lock.NoLock);
            if (TaskNo != null)
            {
                schema = schema.Where(d => d.Task_no == TaskNo);
            }
            if (RelativeTaskNo != null)
            {
                schema = schema.Where(d => d.Relative_task_no == RelativeTaskNo);
            }
            if (rmsNo != null)
            {
                schema = schema.Where(d => d.rms_no == rmsNo);
            }
            if (startCell != null)
            {
                schema = schema.Where(d => d.Start_cell == startCell);
            }
            if (endCell != null)
            {
                schema = schema.Where(d => d.End_Cell == endCell);
            }
            if (palletBarcode != null)
            {
                schema = schema.Where(d => d.pallet_barcode == palletBarcode);
            }
            return schema;
        }


        /// <summary>
        /// V_IOcONTROL
        /// </summary>
        /// <param name="id"></param>
        /// <param name="relativeControlId"></param>
        /// <param name="manageId"></param>
        /// <param name="barcode"></param>
        /// <param name="type"></param>
        /// <param name="level"></param>
        /// <param name="startWarhouse"></param>
        /// <param name="startDeviceCode"></param>
        /// <param name="endWarhouse"></param>
        /// <param name="endDeviceCode"></param>
        /// <param name="preStatus"></param>
        /// <param name="status"></param>
        /// <param name="error"></param>
        /// <param name="beginTimeFrom"></param>
        /// <param name="beginTimeTo"></param>
        /// <param name="endTimeFrom"></param>
        /// <param name="endTimeTo"></param>
        /// <param name="remark"></param>
        /// <returns></returns>
        private ISchema<IO_CONTROL> GetControlSchema(int? id,  string barcode, int? type,
           string startDeviceCode,  string endDeviceCode,
           int? status, bool open, string error, DateTime? beginTimeFrom, DateTime? beginTimeTo,
            string remark)
        {
            var schema = wmsDb.From<IO_CONTROL>().Lock(Infrastructure.Database.Lock.NoLock);
            if (id.HasValue)
            {
                schema = schema.Where(g => g.CONTROL_ID == id.Value);
            }
            if (barcode != null)
            {
                schema = schema.Where(p => p.STOCK_BARCODE.Contains(barcode));
            }
            if (type.HasValue)
            {
                schema = schema.Where(g => g.CONTROL_TASK_TYPE == type.Value);
            }
           
          
            if (startDeviceCode != null)
            {
                schema = schema.Where(p => p.START_DEVICE_CODE.Contains(startDeviceCode));
            }
           
            if (endDeviceCode != null)
            {
                schema = schema.Where(p => p.END_DEVICE_CODE.Contains(endDeviceCode));
            }
        
            if (status.HasValue)
            {
                schema = schema.Where(g => g.CONTROL_STATUS == status.Value);
            }
            if (open)
            {
                schema = schema.Where(OpenOrder.Filter);
            }
            if (error != null)
            {
                schema = schema.Where(p => p.ERROR_TEXT.Contains(error));
            }
            //if (beginTimeFrom.HasValue)
            //{
          
            //    schema = schema.Where(i => i.CONTROL_BEGIN_TIME.HasValue && i.CONTROL_BEGIN_TIME.Value >= beginTimeFrom.Value);
            //}


            //if (beginTimeTo.HasValue)
            //{
            //    schema = schema.Where(i => i.CONTROL_BEGIN_TIME.HasValue && i.CONTROL_BEGIN_TIME.Value <= beginTimeTo.Value);
            //}

            if (remark != null)
            {
                schema = schema.Where(p => p.CONTROL_REMARK.Contains(remark));
            }

            return schema;
        }

        private ISchema<V_IO_CONTROL_HIS> GetControlHisSchema(int? id, string barcode, int? type,
       string startDeviceCode, string endDeviceCode,
       int? status, string error, DateTime? beginTimeFrom, DateTime? beginTimeTo,
        string remark)
        {
            var schema = database.From<V_IO_CONTROL_HIS>().Lock(Infrastructure.Database.Lock.NoLock).Where(p => p.INTERFACE2 !="2" && p.INTERFACE1 == "2"); // 异常完成清单；历史表里还有全部正常完成 / 取消的任务
            if (id.HasValue)
            {
                schema = schema.Where(g => g.CONTROL_ID == id.Value);
            }
            if (barcode != null)
            {
                schema = schema.Where(p => p.STOCK_BARCODE.Contains(barcode));
            }
            if (type.HasValue)
            {
                schema = schema.Where(g => g.CONTROL_TASK_TYPE == type.Value);
            }


            if (startDeviceCode != null)
            {
                schema = schema.Where(p => p.START_DEVICE_CODE.Contains(startDeviceCode));
            }

            if (endDeviceCode != null)
            {
                schema = schema.Where(p => p.END_DEVICE_CODE.Contains(endDeviceCode));
            }

            if (status.HasValue)
            {
                schema = schema.Where(g => g.CONTROL_STATUS == status.Value);
            }
            if (error != null)
            {
                schema = schema.Where(p => p.ERROR_TEXT.Contains(error));
            }
            //if (beginTimeFrom.HasValue)
            //{

            //    schema = schema.Where(i => i.CONTROL_BEGIN_TIME.HasValue && i.CONTROL_BEGIN_TIME.Value >= beginTimeFrom.Value);
            //}


            //if (beginTimeTo.HasValue)
            //{
            //    schema = schema.Where(i => i.CONTROL_BEGIN_TIME.HasValue && i.CONTROL_BEGIN_TIME.Value <= beginTimeTo.Value);
            //}

            if (remark != null)
            {
                schema = schema.Where(p => p.CONTROL_REMARK.Contains(remark));
            }

            return schema;
        }


        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetDeviceCount 方法
         */
        public async Task<int> GetInstructionCount(int? number, int? task, string device, string state, string barcode, DateTime? generatedFrom, DateTime? generatedTo, bool excludeVirtual)
        {
            return (int)(await GetInstructionSchema(number, task, device, state, barcode, generatedFrom, generatedTo, excludeVirtual)
                .Single(i => new { Count = Function.Count(i.TASK_ID) }))
                .Count;
        }

        /// <summary>
        /// 四向车大任务行数
        /// </summary>
        /// <param name="number"></param>
        /// <param name="task"></param>
        /// <param name="kind"></param>
        /// <param name="startDevice"></param>
        /// <param name="startCell"></param>
        /// <param name="endDevice"></param>
        /// <param name="endCell"></param>
        /// <param name="rmsNo"></param>
        /// <param name="state"></param>
        /// <param name="barcode"></param>
        /// <param name="orBarcode"></param>
        /// <param name="sort"></param>
        /// <param name="offset"></param>
        /// <param name="limit"></param>
        /// <returns></returns>
        public async Task<int> GetRmsTaskCount(long? number, long? task, int? kind, int? startDevice, string startCell, int? endDevice, string endCell, int? rmsNo, int? state,
            string barcode, string orBarcode, string sort, int? offset, int? limit)
        {

            return (int)(await GetRmsTaskSchema(number, task, kind, startDevice, startCell, endDevice, endCell, rmsNo, state, barcode, orBarcode)
                    .Single(i => new { Count = Function.Count(i.Task_no) }))
                    .Count;

        }



        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetDeviceList 方法
         */
        public async Task<IEnumerable<Instruction>> GetInstructionList(int? number, int? task, string device, string state, string barcode, DateTime? generatedFrom, DateTime? generatedTo, string sort, int? offset, int? limit, bool excludeVirtual)
        {
            return mapper.Map<IEnumerable<Instruction>>(await GetInstructionSchema(number, task, device, state, barcode, generatedFrom, generatedTo, excludeVirtual)
                .Sort<T_DEVICE_TASK, Instruction>(sort, mapper)
                .Page(offset, limit)
                .Select());
        }

        /*
         * 
         * 
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetRMSTaskList 方法
         * 
         * */
        public async Task<IEnumerable<RmsTask>> GetRMSTaskList(long? number, long? task, int? kind, int? startDevice, string startCell, int? endDevice, string endCell, int? rmsNo, int? state,
         string barcode, string orBarcode, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<RmsTask>>(await GetRmsTaskSchema(number, task, kind, startDevice, startCell, endDevice, endCell, rmsNo, state, barcode, orBarcode)
                   .Sort<RCS_RMS_TASK, RmsTask>(sort, mapper)
                   .Page(offset, limit)
                   .Select());
        }



        public async Task<IEnumerable<Vehicles>> GetVehiclesListAM()
        {
            return mapper.Map<IEnumerable<Vehicles>>(await GetRmsTaskSchemaAM()
                  .Select());
        }




        public async Task<IEnumerable<Vehicles>> GetVehiclesList(int? rmsNo, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<Vehicles>>(await GetVehiclesSchema(rmsNo)
                  .Sort<V_Vehicle, Vehicles>(sort, mapper)
                  .Page(offset, limit)
                  .Select());
        }



        /*
         * 组织 GetTask 相关方法的条件
         */
        private ISchema<T_DEVICE_TASK> GetInstructionSchema(int? number, int? task, string device, string state, string barcode, DateTime? generatedFrom, DateTime? generatedTo, bool excludeVirtual)
        {
            var schema = database.From<T_DEVICE_TASK>().Lock(Infrastructure.Database.Lock.NoLock);
            if (number.HasValue)
            {
                schema = schema.Where(i => i.TASK_NUMBER == number.Value);
            }
            if (task.HasValue)
            {
                schema = schema.Where(i => i.TASK_GROUP == task.Value);
            }
            if (device != null)
            {
                schema = schema.Where(i => i.TASK_START_DEVICE == device);
            }
            if (state != null)
            {
                schema = schema.Where(i => i.TASK_STATUS == state);
            }
            if (barcode != null)
            {
                schema = schema.Where(i => i.TASK_BARCODE.Contains(barcode));
            }
            if (generatedFrom.HasValue)
            {
                schema = schema.Where(i => i.TASK_TIME >= generatedFrom.Value);
            }
            if (generatedTo.HasValue)
            {
                schema = schema.Where(i => i.TASK_TIME <= generatedTo.Value);
            }
            if (excludeVirtual)
            {
                schema = schema.Where(i => i.TASK_TYPE != "LanewayVirtual");
            }
            return schema;
        }


        private ISchema<V_Vehicle> GetVehiclesSchema( int? rmsNo)
        {
            var schema = database.From<V_Vehicle>().Lock(Infrastructure.Database.Lock.NoLock);
            if (rmsNo.HasValue)
            {
                schema = schema.Where(i => i.rms_id == rmsNo.Value);
            }
            return schema;
        }


        private ISchema<V_Vehicle> GetRmsTaskSchemaAM()
        {
            var schema = database.From<V_Vehicle>();
           
           schema = schema.Where(i => i.connected == 1);
            
            return schema;
        }






        private ISchema<RCS_RMS_TASK> GetRmsTaskSchema(long? number, long? task, int? kind, int? startDevice, string startCell, int? endDevice, string endCell, 
            int? rmsNo, int? state,
         string barcode, string orBarcode)
        {
            var schema = database.From<RCS_RMS_TASK>().Lock(Infrastructure.Database.Lock.NoLock);
            if (number.HasValue)
            {
                schema = schema.Where(i => i.Task_no == number.Value);
            }
            if (task.HasValue)
            {
                schema = schema.Where(i => i.Relative_task_no == task.Value);
            }
            if (kind.HasValue)
            {
                schema = schema.Where(i => i.task_kind == kind.Value);
            }
            if (startDevice.HasValue )
            {
                schema = schema.Where(i => i.Start_Device == startDevice);
            }
            if (startCell != null)
            {
                schema = schema.Where(i => i.Start_cell == startCell);
            }
            if (endDevice.HasValue)
            {
                schema = schema.Where(i => i.End_Device == endDevice);
            }
            if (endCell != null)
            {
                schema = schema.Where(i => i.End_Cell == endCell);
            }
            if (rmsNo.HasValue)
            {
                schema = schema.Where(i => i.Rms_no == rmsNo);
            }
            if (state.HasValue)
            {
                schema = schema.Where(i => i.status == state);
            }
            if (barcode !=null)
            {

                schema = schema.Where(i => i.pallet_barcode.Contains(barcode) );

            }
            if (orBarcode != null)
            {

                schema = schema.Where(i => i.origin_pallet_barcode.Contains(orBarcode));

            }
            return schema;
        }





        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetErrorCount 方法
         */
        public async Task<int> GetErrorCount(string device, int? code, DateTime? startFrom, DateTime? startTo, DateTime? endFrom, DateTime? endTo)
        {
            return (int)(await GetErrorSchema(device, code, startFrom, startTo, endFrom, endTo)
                .Single(e => new { Count = Function.Count(e.ERROR_ID) }))
                .Count;
        }

        public async Task<int> GetVehiclesCount(int? rmsNo)
        {
            return (int)(await GetVehiclesSchema(rmsNo)
                   .Single(e => new { Count = Function.Count(e.rms_id) }))
                   .Count;


        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IDeviceService.GetErrorList 方法
         */

        public async Task<IEnumerable<Error>> GetErrorList(string device, int? code, DateTime? startFrom, DateTime? startTo, DateTime? endFrom, DateTime? endTo, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<Error>>(await GetErrorSchema(device, code, startFrom, startTo, endFrom, endTo)
                .Sort<T_DEVICE_ERROR, Error>(sort, mapper)
                .Page(offset, limit)
                .Select());
        }

        /*
         * 组织 GetError 相关方法的条件
         */
        private ISchema<T_DEVICE_ERROR> GetErrorSchema(string device, int? code, DateTime? startFrom, DateTime? startTo, DateTime? endFrom, DateTime? endTo)
        {
            var schema = database.From<T_DEVICE_ERROR>();
            if (device != null)
            {
                schema = schema.Where(e => e.ERROR_DEVICE == device);
            }
            if (code.HasValue)
            {
                schema = schema.Where(e => e.ERROR_CODE == code);
            }
            if (startFrom.HasValue)
            {
                schema = schema.Where(e => e.ERROR_START >= startFrom.Value);
            }
            if (startTo.HasValue)
            {
                schema = schema.Where(e => e.ERROR_START <= startTo.Value);
            }
            if (endFrom.HasValue)
            {
                schema = schema.Where(e => e.ERROR_END >= endFrom.Value);
            }
            if (endTo.HasValue)
            {
                schema = schema.Where(e => e.ERROR_END <= endTo.Value);
            }
            return schema;
        }
        
      
    }
}
