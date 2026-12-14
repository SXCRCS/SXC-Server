using Dapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Interface.Wms
{
    /// <summary>
    /// WCS 远程客户端实现
    /// </summary>
    public partial class IntermediateDbClient(
        IWmsDb database // 数据库连接
    ) : Domain.Interface.RemoteClients.IWmsClient
    {
        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.GetTasks 方法
         */
        public async Task<IEnumerable<JObject>> GetTasks()
        {
            return (await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_STATUS == 0 && c.PRE_CONTROL_STATUS == 0)
                .Select())
                .Select(c => new JObject
                {
                    ["Id"] = c.CONTROL_ID,
                    ["RelId"] = c.RELATIVE_CONTROL_ID,
                    ["WmsId"] = c.MANAGE_ID,
                    ["Barcode"] = c.STOCK_BARCODE,
                    ["Type"] = c.CONTROL_TASK_TYPE,
                    ["Priority"] = c.CONTROL_TASK_LEVEL,
                    ["OriginalWarehouse"] = c.START_WAREHOUSE_CODE,
                    ["Original"] = c.START_DEVICE_CODE,
                    ["DestinationWarehouse"] = c.END_WAREHOUSE_CODE,
                    ["Destination"] = c.END_DEVICE_CODE,
                    ["Status"] = c.CONTROL_STATUS,
                    ["Time"] = c.CONTROL_BEGIN_TIME,
                    ["Remark"] = c.CONTROL_REMARK
                });
        }

        public async Task<IEnumerable<JObject>> GetTasksHis(string unipue)
        {
            return (await database.From<IO_CONTROL>()
                    .Where(c => c.CONTROL_STATUS >900 &&c.MANAGE_ID == unipue)
                    .Select())
                    .Select(c => new JObject
                    {
                        ["CONTROL_ID"] = c.CONTROL_ID,
                        ["RELATIVE_CONTROL_ID"] = c.RELATIVE_CONTROL_ID,
                        ["MANAGE_ID"] = c.MANAGE_ID,
                        ["STOCK_BARCODE"] = c.STOCK_BARCODE,
                        ["MANAGE_TASK_TYPE"] = c.CONTROL_TASK_TYPE,
                        ["CONTROL_TASK_TYPE"] = c.CONTROL_TASK_TYPE,
                        ["CONTROL_TASK_LEVEL"] = c.CONTROL_TASK_LEVEL,
                        ["START_WAREHOUSE_CODE"] = c.START_WAREHOUSE_CODE,
                        ["START_DEVICE_CODE"] = c.START_DEVICE_CODE,
                        ["END_WAREHOUSE_CODE"] = c.END_WAREHOUSE_CODE,
                        ["END_DEVICE_CODE"] = c.END_DEVICE_CODE,
                        ["PRE_CONTROL_STATUS"] = c.PRE_CONTROL_STATUS,
                        ["CONTROL_STATUS"] = c.CONTROL_STATUS,
                        ["ERROR_TEXT"] = c.ERROR_TEXT,
                        ["CONTROL_BEGIN_TIME"] = c.CONTROL_BEGIN_TIME,
                        ["CONTROL_END_TIME"] = c.CONTROL_END_TIME,
                        ["CONTROL_REMARK"] = c.CONTROL_REMARK,
                        ["CONTROL_BATCH"] = c.CONTROL_BATCH,
                        ["GOODS_BARCODE"] = c.GOODS_BARCODE,
                        ["DEVICE_CODE"] = c.DEVICE_CODE,
                        ["MATERIALNAME"] = c.MATERIALNAME,
                        ["INTERFACE1"] = c.INTERFACE1
                    });

        }

        /*
        * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.GetTasksWhichWaiting 方法
        */

        public async Task<IEnumerable<JObject>> GetTasksWhichWaiting()
        {
            return (await database.From<IO_CONTROL>()
                   .Where(c => c.CONTROL_STATUS == 0 && c.CONTROL_TASK_TYPE != 1 && c.CONTROL_TASK_TYPE !=5)
                   .Select())
                   .Select(c => new JObject
                   {
                       ["Id"] = c.CONTROL_ID,
                       ["RelId"] = c.RELATIVE_CONTROL_ID,
                       ["WmsId"] = c.MANAGE_ID,
                       ["Barcode"] = c.STOCK_BARCODE,
                       ["Type"] = c.CONTROL_TASK_TYPE,
                       ["Priority"] = c.CONTROL_TASK_LEVEL,
                       ["OriginalWarehouse"] = c.START_WAREHOUSE_CODE,
                       ["Original"] = c.START_DEVICE_CODE,
                       ["DestinationWarehouse"] = c.END_WAREHOUSE_CODE,
                       ["Destination"] = c.END_DEVICE_CODE,
                       ["Status"] = c.CONTROL_STATUS,
                       ["Time"] = c.CONTROL_BEGIN_TIME,
                       ["Remark"] = c.CONTROL_REMARK
                   });

        }




        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.GetTasksExceptZ 方法
         */
        public async Task<JArray> GetTasksExceptZ()
        {
            var array = new JArray();
            //var a = await database.From<IO_CONTROL>()
            //       .Where(c => c.CONTROL_STATUS != 0)
            //       .Select();
            foreach (var item in await database.From<IO_CONTROL>().Where(c=>c.CONTROL_STATUS!=0).Select())
            {
                array.Add(new JObject
                {
                    ["Id"] = item.CONTROL_ID,
                    ["RelId"] = item.RELATIVE_CONTROL_ID,
                    ["WmsId"] = item.MANAGE_ID,
                    ["Barcode"] = item.STOCK_BARCODE,
                    ["Type"] = item.CONTROL_TASK_TYPE,
                    ["Priority"] = item.CONTROL_TASK_LEVEL,
                    ["OriginalWarehouse"] = item.START_WAREHOUSE_CODE,
                    ["Original"] = item.START_DEVICE_CODE,
                    ["DestinationWarehouse"] = item.END_WAREHOUSE_CODE,
                    ["Destination"] = item.END_DEVICE_CODE,
                    ["Status"] = item.CONTROL_STATUS,
                    ["PreStatus"] = item.PRE_CONTROL_STATUS,
                    ["Time"] = item.CONTROL_BEGIN_TIME,
                    ["Remark"] = item.CONTROL_REMARK,
                    ["INTERFACE1"] = item.INTERFACE1,
                    ["CONTROL_END_TIME"] = item.CONTROL_END_TIME
                });
            }
            return array;

        }






        //public async Task<IEnumerable<JObject>> GetTasksExceptZ()
        //{
        //    var a = await database.From<IO_CONTROL>()
        //           .Where(c => c.CONTROL_STATUS != 0)
        //           .Select();



        //    return (await database.From<IO_CONTROL>()
        //           .Where(c => c.CONTROL_STATUS !=0)
        //           .Select())
        //           .Select(c => new JObject
        //           {
        //               ["Id"] = c.CONTROL_ID,
        //               ["RelId"] = c.RELATIVE_CONTROL_ID,
        //               ["WmsId"] = c.MANAGE_ID,
        //               ["Barcode"] = c.STOCK_BARCODE,
        //               ["Type"] = c.CONTROL_TASK_TYPE,
        //               ["Priority"] = c.CONTROL_TASK_LEVEL,
        //               ["OriginalWarehouse"] = c.START_WAREHOUSE_CODE,
        //               ["Original"] = c.START_DEVICE_CODE,
        //               ["DestinationWarehouse"] = c.END_WAREHOUSE_CODE,
        //               ["Destination"] = c.END_DEVICE_CODE,
        //               ["Status"] = c.CONTROL_STATUS,
        //               ["PreStatus"] = c.PRE_CONTROL_STATUS,
        //               ["Time"] = c.CONTROL_BEGIN_TIME,
        //               ["Remark"] = c.CONTROL_REMARK,
        //               ["INTERFACE1"] = c.INTERFACE1,
        //               ["CONTROL_END_TIME"] = c.CONTROL_END_TIME


        //           });
        //}

        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.GetApply 方法
         * Update KUn 3.0 为了优化给安迈接口用
         * 1.当前申请能不能被处理在当前里面做逻辑
         * 任务表里不存在 到当前起点为终点的任务存在   四向车 和 输送线的二段式
         */
        public async Task<JArray> GetApply()
        {
            var array = new JArray();
            foreach (var item in await database.From<IO_CONTROL_APPLY>().Select())
            {
                // 如果存在一个目标设备为当前申请设备的未完成任务，则认为作业拥塞，后续周期再做处理
                //用来给多段输送用 防止串
                if ((await database.From<IO_CONTROL>()
                    .Where(c => c.STOCK_BARCODE == item.STOCK_BARCODE && c.END_DEVICE_CODE == item.DEVICE_CODE&& c.CONTROL_STATUS !=999)
                    .Single(c => new { Count = Function.Count(c.CONTROL_ID) })).Count > 0)
                {
                    continue;
                }
                array.Add(new JObject
                {
                    ["Unique"] = item.CONTROL_APPLY_ID,
                    ["Relative"] = item.CONTROL_ID ?? 0,
                    ["Type"] = int.TryParse(item.CONTROL_APPLY_TYPE, out var i) ? i : 0,
                    ["Warehouse"] = item.WAREHOUSE_CODE,
                    ["Device"] = item.DEVICE_CODE,
                    ["Barcode"] = item.STOCK_BARCODE,
                    ["Parameter"] = item.CONTROL_APPLY_PARAMETER,
                    ["weight"] = item.CONTROL_APPLY_PARA01,
                    ["RequestTHeight"] = item.CONTROL_APPLY_PARA02,
                    ["Timestamp"] = DateTime.TryParse(item.CREATE_TIME, out var dt) ? dt : DateTime.Now
                });
            }
            return array;
        }



        public async Task<IEnumerable<JObject>> GetTasksChangeLayer()
        {
            return (await database.From<IO_CONTROL>()
                   .Where(c => c.CONTROL_STATUS < 900 && c.CONTROL_TASK_TYPE ==5)
                   .Select())
                   .Select(c => new JObject
                   {
                       ["Id"] = c.CONTROL_ID,
                       ["RelId"] = c.RELATIVE_CONTROL_ID,
                       ["WmsId"] = c.MANAGE_ID,
                       ["Barcode"] = c.STOCK_BARCODE,
                       ["Type"] = c.CONTROL_TASK_TYPE,
                       ["Priority"] = c.CONTROL_TASK_LEVEL,
                       ["OriginalWarehouse"] = c.START_WAREHOUSE_CODE,
                       ["Original"] = c.START_DEVICE_CODE,
                       ["DestinationWarehouse"] = c.END_WAREHOUSE_CODE,
                       ["Destination"] = c.END_DEVICE_CODE,
                       ["Status"] = c.CONTROL_STATUS,
                       ["Time"] = c.CONTROL_BEGIN_TIME,
                       ["Remark"] = c.CONTROL_REMARK
                   });


        }

        /// <summary>
        /// Update KUn 3.0 当前层的入库任务数
        /// </summary>
        /// <param name="layer"></param>
        /// <returns></returns>
        public async Task<int> GetTasksInTask(string layer)
        {
            //var entity = await database.From<IO_CONTROL>()
            //       .Where(c => c.CONTROL_STATUS < 900 && c.CONTROL_TASK_TYPE == 1 && c.DEVICE_CODE == layer)
            //       .Select();
            //return entity.Count();

            var entity = await database.From<IO_CONTROL>()
                 .Where(c => c.CONTROL_STATUS < 900 && c.CONTROL_TASK_TYPE == 1 )
                 .Select();
            int intLayer = Convert.ToInt32(layer);
            //var filteredList = entity.Where(c => int.Parse(c.END_DEVICE_CODE.Split('-').Last()) == intLayer).ToList();
            var matchedList = entity.Where(c =>
            {
                var code = c.END_DEVICE_CODE;

                if (code.Contains('-'))
                {
                    code = code.Split('-').First();
                }
                return int.Parse(code) == intLayer;
            }).ToList();
            return matchedList.Count();
        }


        /**
         * Update KUn 3.0 实现当前行申请的删除
         */
        public async Task<int> ApplyDelete(string unique)
        {
            int intUnique = Convert.ToInt32(unique);
            var resCount = await database.From<IO_CONTROL_APPLY>()
                   .Where(c => c.CONTROL_APPLY_ID == intUnique).Delete();
                   
            return  resCount;
        }
        /**
        * Update KUn 3.0 实现当前行申请的删除
        */
        public async Task<int> IODelete(string unique,int Id)
        {
            var resCount = await database.From<IO_CONTROL>()
                   .Where(c => c.MANAGE_ID == unique && c.CONTROL_ID ==Id).Delete();

            return resCount;
        }

        public async Task<int> UpdateRemark(string unique,string message)
        {

            var resCount = await database.From<IO_CONTROL>()
                       .Where(c => c.CONTROL_ID == Convert.ToInt32(message)&& c.CONTROL_TASK_TYPE !=5).Update(new { CONTROL_REMARK = unique }); ;

            return resCount;


        }





        /// <summary>
        /// Update KUn 3.0 
        /// 当前层换层进入 和 离开的车数 综合
        /// </summary>
        /// <param name="layer"></param>
        /// <returns></returns>
        public async Task<int> GetTasksChangeLayer(string layer)
        {
            var entity = await database.From<IO_CONTROL>()
                    .Where(c => c.CONTROL_STATUS < 900 && c.CONTROL_TASK_TYPE == 5)
                    .Select();

            int intLayer = Convert.ToInt32(layer);
            var matchedList = entity.Where(c =>
            {
                var code = c.START_DEVICE_CODE;

                if (code.Contains('-'))
                {
                    code = code.Split('-').First();
                }
                return int.Parse(code) == intLayer;
            }).ToList();

            var matchedAddList = entity.Where(c =>
            {
                var code = c.END_DEVICE_CODE;

                if (code.Contains('-'))
                {
                    code = code.Split('-').First();
                }
                return int.Parse(code) == intLayer;
            }).ToList();
            ////当前层离开的车数
            //int intLeaveCount = matchedList.Count();
            ////当前层进入的车数
            //int intAddCount = matchedAddList.Count();
            ////车数差值
            //int intReCount = intAddCount - intLeaveCount;

            int intReCount = matchedAddList.Count - matchedList.Count;
            return intReCount;
        }

        /// <summary>
        /// 有没有到当前终点的任务
        /// </summary>
        /// <param name="station"></param>
        /// <returns></returns>
        public async Task<int> GetApplyTasks(string station)
        {

            var entity = await database.From<IO_CONTROL>()
                       .Where(c => c.END_DEVICE_CODE == station && c.CONTROL_TASK_TYPE == 2)
                       .Select();

            return entity.Count();

        }
        /// <summary>
        /// 当前车的换层任务数
        /// </summary>
        /// <param name="station"></param>
        /// <returns></returns>
        public async Task<int> GetChangeLayerTasks(string station)
        {
            var entity = await database.From<IO_CONTROL>()
                           .Where(c => c.CONTROL_REMARK == station && c.CONTROL_TASK_TYPE == 5)
                           .Select();

            return entity.Count();
        }





        public async Task<int> GetApplyTasksInsert(string station)
        {

            var entity = await database.From<IO_CONTROL_APPLY>()
                          .Where(c => c.DEVICE_CODE == station )
                          .Select();

            return entity.Count();

        }



        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.GetTasks 方法
         */
        public async Task<JObject> GetTask(int id)
        {
            var entity = await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_ID == id)
                .Single();
            return entity == null ? null : new JObject
            {
                ["Id"] = entity.CONTROL_ID,
                ["RelId"] = entity.RELATIVE_CONTROL_ID,
                ["WmsId"] = entity.MANAGE_ID,
                ["Barcode"] = entity.STOCK_BARCODE,
                ["Type"] = entity.CONTROL_TASK_TYPE,
                ["Priority"] = entity.CONTROL_TASK_LEVEL,
                ["OriginalWarehouse"] = entity.START_WAREHOUSE_CODE,
                ["Original"] = entity.START_DEVICE_CODE,
                ["DestinationWarehouse"] = entity.END_WAREHOUSE_CODE,
                ["Destination"] = entity.END_DEVICE_CODE,
                ["Status"] = entity.CONTROL_STATUS,
                ["Time"] = entity.CONTROL_BEGIN_TIME,
                ["Remark"] = entity.CONTROL_REMARK
            };
        }

        public async Task<JObject> GetTaskByManageId(string strManageId)
        {
            var entity = await database.From<IO_CONTROL>()
                .Where(c => c.MANAGE_ID == strManageId)
                .Single();
            return entity == null ? null : new JObject
            {
                ["Id"] = entity.CONTROL_ID,
                ["RelId"] = entity.RELATIVE_CONTROL_ID,
                ["WmsId"] = entity.MANAGE_ID,
                ["Barcode"] = entity.STOCK_BARCODE,
                ["Type"] = entity.CONTROL_TASK_TYPE,
                ["Priority"] = entity.CONTROL_TASK_LEVEL,
                ["OriginalWarehouse"] = entity.START_WAREHOUSE_CODE,
                ["Original"] = entity.START_DEVICE_CODE,
                ["DestinationWarehouse"] = entity.END_WAREHOUSE_CODE,
                ["Destination"] = entity.END_DEVICE_CODE,
                ["Status"] = entity.CONTROL_STATUS,
                ["Time"] = entity.CONTROL_BEGIN_TIME,
                ["Remark"] = entity.CONTROL_REMARK
            };
        }


        public async Task<JObject> GetTaskByBarcode(string barcode)
        {
            var entity = await database.From<IO_CONTROL>()
                .Where(c => c.STOCK_BARCODE == barcode)
                .Single();
            return entity == null ? null : new JObject
            {
                ["Id"] = entity.CONTROL_ID,
                ["RelId"] = entity.RELATIVE_CONTROL_ID,
                ["WmsId"] = entity.MANAGE_ID,
                ["Barcode"] = entity.STOCK_BARCODE,
                ["Type"] = entity.CONTROL_TASK_TYPE,
                ["Priority"] = entity.CONTROL_TASK_LEVEL,
                ["OriginalWarehouse"] = entity.START_WAREHOUSE_CODE,
                ["Original"] = entity.START_DEVICE_CODE,
                ["DestinationWarehouse"] = entity.END_WAREHOUSE_CODE,
                ["Destination"] = entity.END_DEVICE_CODE,
                ["Status"] = entity.CONTROL_STATUS,
                ["Time"] = entity.CONTROL_BEGIN_TIME,
                ["Remark"] = entity.CONTROL_REMARK
            };
        }
















        public async Task<int> GetCrossTask(string vehical)
        {

            var entity = await database.From<IO_CONTROL>()
                    .Where(c => c.CONTROL_TASK_TYPE == 99 && c.CONTROL_TASK_TYPE == 5&& c.CONTROL_REMARK != vehical)
                    .Select();

            return entity.Count();
        }


        public async Task<int> GetChangeLayerTask()
        {

            var entity = await database.From<IO_CONTROL>()
                    .Where(c => c.CONTROL_TASK_TYPE == 5 && c.CONTROL_STATUS <900 && c.CONTROL_STATUS > 0)
                    .Select();

            return entity.Count();
        }

        public async Task<int> GetManageID(string manageID)
        {
            var entity = await database.From<IO_CONTROL>()
                        .Where(c => c.CONTROL_TASK_TYPE == 1 && c.MANAGE_ID == manageID)
                        .Select();

            return entity.Count();


        }


        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.AcceptTask 方法
         */
        public async Task AcceptTask(int id)
        {
            await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_ID == id)
                .Update(new { CONTROL_STATUS = 7 });
        }

        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.ExecuteTask 方法
         */
        public async Task ExecuteTask(int id)
        {
            await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_ID == id)
                .Update(new { CONTROL_STATUS = 10 });
        }
        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.IOControlUpdate 方法
         */
        public async Task<int> IOControlUpdate(string id,string value)
        {

           var res =  await database.From<IO_CONTROL>()
                  .Where(c => c.MANAGE_ID == id && c.PRE_CONTROL_STATUS != c.CONTROL_STATUS)
                  .Update(new { PRE_CONTROL_STATUS = value });
            return res;
        }


        public async Task<int> IOControlApplyStation(int id, string value)
        {
            var res = await database.From<IO_CONTROL>()
                     .Where(c => c.CONTROL_ID == id)
                     .Update(new { END_DEVICE_CODE = value });
            return res;


        }





        public async Task<int> changePriorityWmsTask(string id, string value)
        {
            var res = await database.From<IO_CONTROL>()
                     .Where(c => c.MANAGE_ID == id && c.CONTROL_TASK_LEVEL != value)
                     .Update(new { CONTROL_TASK_LEVEL = value });
            return res;
        }

        public async Task<int> UpdateErrorComplete(int id, string value)
        {
            var res = await database.From<IO_CONTROL>()
                        .Where(c => c.CONTROL_ID == id && c.INTERFACE1 != value)
                        .Update(new { INTERFACE1 = value });
            return res;
        }

        public async Task<int> cheackBarcodeRemark(int id, string value)
        {

            var res = await database.From<IO_CONTROL_HIS>()
                        .Where(c => c.CONTROL_ID == id && c.INTERFACE2 != "2")
                        .Update(new { 
                            INTERFACE2 = 2,
                            CONTROL_REMARK = value
                        });
            return res;
        }






        public async Task<int> DeleteIO(int id)
        {
            var res = await database.From<IO_CONTROL>()
                          .Where(c => c.CONTROL_ID == id)
                          .Delete();
            return res;


        }

        public async Task VehicleExecuteTask(int id)
        {
            await database.From<IO_CONTROL>()
                    .Where(c => c.CONTROL_ID == id)
                    .Update(new { CONTROL_STATUS = 11 });

        }
        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.UpdateInterfaceIoControl 方法
         */
        public async Task UpdateInterfaceIoControl(int id, string value)
        {
            await database.From<IO_CONTROL>()
                    .Where(c => c.CONTROL_ID == id)
                    .Update(new { INTERFACE1 = value });
        }

        public async Task VehicleCompleteTask(int id)
        {

            await database.From<IO_CONTROL>()
                       .Where(c => c.CONTROL_ID == id)
                       .Update(new { CONTROL_STATUS =12 });

        }

        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.CancelTask 方法
         */
        public async Task CancelTask(int id)
        {
            await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_ID == id)
                .Update(new
                {
                    CONTROL_STATUS = 900,
                    CONTROL_END_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.CompleteTask 方法
         */
        public async Task CompleteTask(int id)
        {
            await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_ID == id)
                .Update(new
                {
                    CONTROL_STATUS = 999,
                    CONTROL_END_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.ApplyTask 方法
         */
        public async Task ApplyTask(int type, int warehouse, string device, JObject parameter, DateTime timestamp)
        {
            var barcode = parameter.Value<string>("barcode") ?? "111111";
            //新增的 CONTROL_APPLY_PARAMETER = parameter.Value<string>("Parameter"), Update KUn 3.0
            await database.From<IO_CONTROL_APPLY>()
                .Add(new()
                {
                    CONTROL_APPLY_TYPE = type.ToString(),
                    WAREHOUSE_CODE = warehouse.ToString(),
                    DEVICE_CODE = device,
                    STOCK_BARCODE = barcode,
                    CREATE_TIME = timestamp.ToString("yyyy-MM-dd HH:mm:ss"),
                    CONTROL_APPLY_PARAMETER = parameter.Value<string>("Parameter"),
                    CONTROL_APPLY_PARA02 = parameter.Value<string>("size")
                });
        }

        /*
        *  安迈申请增加 Update KUn 3.0
        */
        public async Task ApplyTask(int type,int requestTaskType,int warehouse, string device, JObject parameter, DateTime timestamp)
        {
            //1 底货 2 高货
            var barcode = parameter.Value<string>("barcode") ?? "EmptyPallet";
                    
            await database.From<IO_CONTROL_APPLY>()
                .Add(new()
                {
                    CONTROL_APPLY_TYPE = type.ToString(),
                    WAREHOUSE_CODE = warehouse.ToString(),
                    DEVICE_CODE = device,
                    STOCK_BARCODE = barcode,
                    CREATE_TIME = timestamp.ToString("yyyy-MM-dd HH:mm:ss"),
                    CONTROL_APPLY_PARAMETER = requestTaskType.ToString(),
                    CONTROL_APPLY_PARA01 = parameter.Value<string>("weight"),
                    CONTROL_APPLY_PARA02 = parameter.Value<string>("size"),
                    APPLY_TASK_STATUS =0
                });
        }

        /// <summary>
        /// 换层任务插入
        /// </summary>
        /// <param name="type"></param>
        /// <param name="warehouse"></param>
        /// <param name="device"></param>
        /// <param name="parameter"></param>
        /// <param name="timestamp"></param>
        /// <returns></returns>
        public async Task InsertTask(int type, int warehouse, string device, JObject parameter, DateTime timestamp)
        {
            try
            {
                var aa = await database.From<IO_CONTROL>()
                         .Add(new()
                         {
                             STOCK_BARCODE = parameter.Value<string>("barcode"),
                             RELATIVE_CONTROL_ID = -1,
                             MANAGE_ID = "0",
                             CONTROL_TASK_TYPE = type,
                             CONTROL_TASK_LEVEL = "100",
                             START_WAREHOUSE_CODE = warehouse.ToString(),
                             START_DEVICE_CODE = parameter.Value<string>("startCell"),
                             END_WAREHOUSE_CODE = warehouse.ToString(),
                             END_DEVICE_CODE = parameter.Value<string>("endCell"),
                             PRE_CONTROL_STATUS = 0,
                             CONTROL_STATUS = 0,
                             CONTROL_BEGIN_TIME = DateTime.Parse(timestamp.ToString("yyyy-MM-dd HH:mm:ss")),
                             CONTROL_REMARK = device
                         });
                var controlId = aa != null ? Convert.ToInt32(aa) : 0;
                if (controlId > 0)
                {
                    await UpsertBusinessFlowTraceAsync(
                        controlId, type, parameter.Value<string>("barcode"), "0",
                        null, null, DateTime.Parse(timestamp.ToString("yyyy-MM-dd HH:mm:ss")));
                }
            }
            catch (Exception ex)
            {

                throw;
            }
           
        }

        /// <summary>
        /// 安迈增加新任务
        /// Update KUn 3.0
        /// </summary>
        /// <param name="type"></param>
        /// <param name="warehouse"></param>
        /// <param name="device"></param>
        /// <param name="parameter"></param>
        /// <param name="timestamp"></param>
        /// <returns></returns>
        public async Task<int>  InsertAMTask(int type, int warehouse, string device, JObject parameter, DateTime timestamp)
        {

            //var STOCK_BARCODE = parameter.Value<string>("containerCode");
            //var MANAGE_TASK_TYPE = "1";
            //var CONTROL_TASK_LEVEL = parameter.Value<string>("priority");
            //var START_WAREHOUSE_CODE = warehouse.ToString();
            //var START_DEVICE_CODE = parameter.Value<string>("startNode");
            //var END_WAREHOUSE_CODE = warehouse.ToString();
            //var END_DEVICE_CODE = parameter.Value<string>("endNode");
            //var PRE_CONTROL_STATUS = 0;
            //var CONTROL_STATUS = 0;
            //var CONTROL_BEGIN_TIME = timestamp.ToString("yyyy-MM-dd HH:mm:ss");
            //var CONTROL_REMARK = "-";
            //var CONTROL_BATCH = parameter.Value<string>("batchNo");
            //var GOODS_BARCODE = parameter.Value<string>("materialCode");
            //var MATERIALNAME = parameter.Value<string>("materialName");




            //MANAGE_ID 对应 taskId
            //var manageID = parameter.Value<int>("taskId");

            var MANAGE_ID = parameter.Value<string>("taskId");
            var a = await database.From<IO_CONTROL>()
                        .Where(c=>c.MANAGE_ID != MANAGE_ID || c.MANAGE_ID =="0")
                       .Add(new()
                       {
                           RELATIVE_CONTROL_ID = -1,
                           MANAGE_ID = parameter.Value<string>("taskId"),
                           STOCK_BARCODE = parameter.Value<string>("containerCode"),
                           MANAGE_TASK_TYPE = "1",
                           CONTROL_TASK_TYPE = type,
                           CONTROL_TASK_LEVEL = parameter.Value<string>("priority"),
                           START_WAREHOUSE_CODE = warehouse.ToString(),
                           START_DEVICE_CODE = parameter.Value<string>("startNode"),
                           END_WAREHOUSE_CODE = warehouse.ToString(),
                           END_DEVICE_CODE = parameter.Value<string>("endNode"),
                           PRE_CONTROL_STATUS = 0,
                           CONTROL_STATUS = 0,
                           CONTROL_BEGIN_TIME = DateTime.Parse(timestamp.ToString("yyyy-MM-dd HH:mm:ss")),
                           CONTROL_REMARK = "-",
                           CONTROL_BATCH = parameter.Value<string>("batchNo"),
                           GOODS_BARCODE = parameter.Value<string>("materialCode"),
                           MATERIALNAME = parameter.Value<string>("materialName"),
                           INTERFACE1 = "0"
                       });
            //var a = await database.From<IO_CONTROL>()
            //           .Add(new()
            //           {
            //               RELATIVE_CONTROL_ID = -1,
            //               MANAGE_ID = MANAGE_ID,
            //               STOCK_BARCODE = STOCK_BARCODE,
            //               MANAGE_TASK_TYPE= MANAGE_TASK_TYPE, 
            //               CONTROL_TASK_TYPE = type,
            //               CONTROL_TASK_LEVEL = CONTROL_TASK_LEVEL,
            //               START_WAREHOUSE_CODE = START_WAREHOUSE_CODE,
            //               START_DEVICE_CODE = START_DEVICE_CODE,
            //               END_WAREHOUSE_CODE = END_WAREHOUSE_CODE,
            //               END_DEVICE_CODE = END_DEVICE_CODE,
            //               PRE_CONTROL_STATUS = PRE_CONTROL_STATUS,
            //               CONTROL_STATUS = CONTROL_STATUS,
            //               CONTROL_BEGIN_TIME = CONTROL_BEGIN_TIME,
            //               CONTROL_REMARK = CONTROL_REMARK,
            //               CONTROL_BATCH = CONTROL_BATCH,
            //               GOODS_BARCODE = GOODS_BARCODE,
            //               MATERIALNAME = MATERIALNAME
            //           });




            int controlId = a != null ? Convert.ToInt32(a) : 0;
            int intbb = 0;
            if (controlId != 0)
            {
                intbb = 1;
                DateTime? scanAt = DateTime.TryParse(parameter.Value<string>("_scanTime"), out var parsedScanAt)
                    ? parsedScanAt : null;
                var scanDevice = parameter.Value<string>("_scanDevice");
                await UpsertBusinessFlowTraceAsync(
                    controlId, type, parameter.Value<string>("containerCode"), MANAGE_ID,
                    scanAt, scanDevice, DateTime.Parse(timestamp.ToString("yyyy-MM-dd HH:mm:ss")));
            }
            return intbb;

        }

        private async Task UpsertBusinessFlowTraceAsync(
            int controlId, int taskKind, string barcode, string manageId,
            DateTime? plcScanAtLocal, string plcScanDevice, DateTime? wmsReceivedAtLocal)
        {
            try
            {
                const string sql = """
                    IF OBJECT_ID(N'dbo.business_flow_trace', N'U') IS NOT NULL
                    BEGIN
                        IF EXISTS (SELECT 1 FROM dbo.business_flow_trace WHERE control_id = @ControlId)
                            UPDATE dbo.business_flow_trace
                            SET task_kind = COALESCE(@TaskKind, task_kind),
                                barcode = COALESCE(@Barcode, barcode),
                                manage_id = COALESCE(@ManageId, manage_id),
                                plc_scan_at_local = COALESCE(@PlcScanAt, plc_scan_at_local),
                                plc_scan_device = COALESCE(@PlcScanDevice, plc_scan_device),
                                wms_received_at_local = COALESCE(@WmsReceivedAt, wms_received_at_local),
                                updated_at_utc = SYSUTCDATETIME()
                            WHERE control_id = @ControlId;
                        ELSE
                            INSERT INTO dbo.business_flow_trace
                                (control_id, task_kind, barcode, manage_id, plc_scan_at_local, plc_scan_device, wms_received_at_local)
                            VALUES
                                (@ControlId, @TaskKind, @Barcode, @ManageId, @PlcScanAt, @PlcScanDevice, @WmsReceivedAt);
                    END
                    """;
                var ctx = database.Context;
                await ctx.Connection.ExecuteAsync(
                    sql,
                    new
                    {
                        ControlId = controlId,
                        TaskKind = taskKind,
                        Barcode = string.IsNullOrWhiteSpace(barcode) ? null : barcode.Trim(),
                        ManageId = string.IsNullOrWhiteSpace(manageId) ? null : manageId.Trim(),
                        PlcScanAt = plcScanAtLocal,
                        PlcScanDevice = string.IsNullOrWhiteSpace(plcScanDevice) ? null : plcScanDevice.Trim(),
                        WmsReceivedAt = wmsReceivedAtLocal
                    },
                    ctx.Transaction);
            }
            catch
            {
                // 追溯辅助留痕失败不得阻塞主业务入库/出库建单
            }
        }




        /// <summary>
        /// 插入IO_CONTROL_HIS
        /// Update KUn 3.0 
        /// </summary>
        /// <param name="parameter"></param>
        /// <returns></returns>
        public async Task<int> InsertIO_CONTROL_HIS(JObject parameter)
        {
                var a = await database.From<IO_CONTROL_HIS>()
                        .Add(new()
                        {
                            CONTROL_ID = parameter.Value<int>("CONTROL_ID"),
                            RELATIVE_CONTROL_ID = parameter.Value<int>("RELATIVE_CONTROL_ID"),
                            MANAGE_ID = parameter.Value<string>("MANAGE_ID"),
                            STOCK_BARCODE = parameter.Value<string>("STOCK_BARCODE"),
                            MANAGE_TASK_TYPE = parameter.Value<string>("MANAGE_TASK_TYPE"),
                            CONTROL_TASK_TYPE = parameter.Value<int>("CONTROL_TASK_TYPE"),
                            CONTROL_TASK_LEVEL = parameter.Value<string>("CONTROL_TASK_LEVEL"),
                            START_WAREHOUSE_CODE = parameter.Value<string>("START_WAREHOUSE_CODE"),
                            START_DEVICE_CODE = parameter.Value<string>("START_DEVICE_CODE"),
                            END_WAREHOUSE_CODE = parameter.Value<string>("END_WAREHOUSE_CODE"),
                            END_DEVICE_CODE = parameter.Value<string>("END_DEVICE_CODE"),
                            PRE_CONTROL_STATUS = parameter.Value<int>("PRE_CONTROL_STATUS"),
                            CONTROL_STATUS = parameter.Value<int>("CONTROL_STATUS"),
                            ERROR_TEXT = parameter.Value<string>("ERROR_TEXT"),
                            CONTROL_BEGIN_TIME = parameter.Value<string>("CONTROL_BEGIN_TIME"),
                            CONTROL_END_TIME = parameter.Value<string>("CONTROL_END_TIME"),
                            CONTROL_REMARK = parameter.Value<string>("CONTROL_REMARK"),
                            CONTROL_BATCH = parameter.Value<string>("CONTROL_BATCH"),
                            GOODS_BARCODE = parameter.Value<string>("GOODS_BARCODE"),
                            DEVICE_CODE = parameter.Value<string>("DEVICE_CODE"),
                            MATERIALNAME = parameter.Value<string>("MATERIALNAME"),
                            INTERFACE1 = parameter.Value<string>("INTERFACE1"),
                            INTERFACE2 = "-"

                        });
           
            int intbb = 0;
            if (a is not { })
            {
                intbb = 1;
            }
            return intbb;
        }
    }
}
