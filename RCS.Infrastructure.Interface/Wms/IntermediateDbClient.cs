using Google.Protobuf.WellKnownTypes;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default.Entities;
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
    /// 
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
            //KingKUn: 2026-12-22 说明 数据库小彩蛋
            //业务代码 IntermediateDbClient.GetTasks()
            //        |
            //        v
            //IWmsDb database WMS 库连接
            //        |
            //        v
            //IDatabase.From<IO_CONTROL>() 指定表
            //        |
            //        v
            //ISchema<IO_CONTROL>              单表操作草稿
            //        |
            //        +--> Where(...)          翻译成 WHERE，先不执行
            //        +--> OrderBy(...)        翻译成 ORDER BY，先不执行
            //        |
            //        v
            //Select() / Update() / Delete()   这时才生成 SQL 并执行
            //        |
            //        v
            //MssqlDapperContext + Dapper 在当前连接和事务上跑 SQL
            //        |
            //        v
            //IO_CONTROL 实体 / 影响行数
            //        |
            //        v
            //Initialize()  清空本次条件，方便下次复用

            return (await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_STATUS == 0 && c.PRE_CONTROL_STATUS == 0 && c.START_WAREHOUSE_CODE =="1"&& c.END_WAREHOUSE_CODE =="1")
                .OrderBy(c => c.CONTROL_TASK_LEVEL, Order.Descending)
                .OrderBy(c => c.CONTROL_ID, Order.Ascending)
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
                    ["Remark"] = c.CONTROL_REMARK,
                    ["Status"] = c.CONTROL_STATUS,
                    ["Error"] = c.ERROR_TEXT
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
                ["Error"] = entity.ERROR_TEXT,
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
         * KIingKUn 2026-12-22 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.AcceptTask 方法 更新 c.CONTROL_STATUS == 0
         */
        public async Task AcceptTask(int id)
        {
            await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_ID == id && c.CONTROL_STATUS == 0)
                .Update(new { CONTROL_STATUS = 7, ERROR_TEXT = "" });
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






        public async Task<int> DeleteIO(int id, string cancelledBy)
        {
            // 还没拆分指令就取消的任务直接走这里删行：先按取消（900）归档，历史里不缺单
            if (await database.From<IO_CONTROL>().Where(c => c.CONTROL_ID == id).Single() is { } row && !(row.CONTROL_STATUS >= 900))
            {
                await CancelTask(id, cancelledBy);
            }
            var res = await database.From<IO_CONTROL>()
                          .Where(c => c.CONTROL_ID == id)
                          .Delete();
            return res;


        }

        // 已送到（12）、已取消（900 起）的不改回执行中：“开始执行”会比它们晚到，重启后也会再回告一次
        public async Task VehicleExecuteTask(int id)
        {
            await database.From<IO_CONTROL>()
                    .Where(c => c.CONTROL_ID == id && c.CONTROL_STATUS < 12)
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

        // 已取消、已完成（900 起）的不改回已送到
        public async Task VehicleCompleteTask(int id)
        {

            await database.From<IO_CONTROL>()
                       .Where(c => c.CONTROL_ID == id && c.CONTROL_STATUS < 900)
                       .Update(new { CONTROL_STATUS = 12, ERROR_TEXT = "" });

        }

        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.FailTask 方法
         */
        public async Task FailTask(int id, string reason)
        {
            await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_ID == id)
                .Update(new { ERROR_TEXT = reason });
        }

        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.CancelTask 方法
         */
        public async Task CancelTask(int id, string cancelledBy)
        {
            // 已经取消过的不再做：收尾中断后会重复通知，这时不一定还知道取消人，重新归档会把它盖掉
            if (await database.From<IO_CONTROL>().Where(c => c.CONTROL_ID == id).Single() is { CONTROL_STATUS: 900 }) return;
            await database.From<IO_CONTROL>()
                .Where(c => c.CONTROL_ID == id)
                .Update(new
                {
                    CONTROL_STATUS = 900,
                    CONTROL_END_TIME = DateTime.Now
                });
            await ArchiveTask(id, cancelledBy);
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
            await ArchiveTask(id);
        }

        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.ApplyTask 方法
         * 写申请表，同时记到历史表；两次写入在同一个工作单元里，一起提交
         */
        public async Task ApplyTask(int type, int warehouse, string device, JObject parameter, DateTime timestamp)
        {
            var apply = new IO_CONTROL_APPLY
            {
                CONTROL_APPLY_TYPE = type.ToString(),
                WAREHOUSE_CODE = warehouse.ToString(),
                DEVICE_CODE = device,
                STOCK_BARCODE = parameter.Value<string>("barcode") ?? "111111",
                APPLY_TASK_STATUS = 0,
                CREATE_TIME = timestamp.ToString("yyyy-MM-dd HH:mm:ss"),
                CONTROL_APPLY_PARAMETER = parameter.Value<string>("Parameter"),
                CONTROL_APPLY_PARA01 = parameter.Value<string>("weight"),
                CONTROL_APPLY_PARA02 = parameter.Value<string>("size")
            };
            var id = await database.From<IO_CONTROL_APPLY>().Add(apply);

            await database.From<IO_CONTROL_APPLY_HIS>()
                .Add(new()
                {
                    CONTROL_APPLY_ID = Convert.ToInt32(id),
                    CONTROL_ID = apply.CONTROL_ID,
                    CONTROL_APPLY_TYPE = apply.CONTROL_APPLY_TYPE,
                    WAREHOUSE_CODE = apply.WAREHOUSE_CODE,
                    DEVICE_CODE = apply.DEVICE_CODE,
                    STOCK_BARCODE = apply.STOCK_BARCODE,
                    APPLY_TASK_STATUS = apply.APPLY_TASK_STATUS,
                    CREATE_TIME = apply.CREATE_TIME,
                    CONTROL_APPLY_PARAMETER = apply.CONTROL_APPLY_PARAMETER,
                    CONTROL_APPLY_REMARK = apply.CONTROL_APPLY_REMARK,
                    CONTROL_APPLY_PARA01 = apply.CONTROL_APPLY_PARA01,
                    CONTROL_APPLY_PARA02 = apply.CONTROL_APPLY_PARA02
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

            var MANAGE_ID = parameter.Value<string>("taskId");
            var a = await database.From<IO_CONTROL>()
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
                barcode = string.IsNullOrWhiteSpace(barcode) ? null : barcode.Trim();
                manageId = string.IsNullOrWhiteSpace(manageId) ? null : manageId.Trim();
                plcScanDevice = string.IsNullOrWhiteSpace(plcScanDevice) ? null : plcScanDevice.Trim();

                var trace = await database.From<business_flow_trace>().Where(t => t.control_id == controlId).Single();
                if (trace == null)
                {
                    await database.From<business_flow_trace>()
                        .Add(new()
                        {
                            control_id = controlId,
                            task_kind = taskKind,
                            barcode = barcode,
                            manage_id = manageId,
                            plc_scan_at_local = plcScanAtLocal,
                            plc_scan_device = plcScanDevice,
                            wms_received_at_local = wmsReceivedAtLocal,
                            created_at_utc = DateTime.UtcNow,
                            updated_at_utc = DateTime.UtcNow
                        });
                }
                else
                {
                    // 没传的字段保留原值
                    trace.task_kind = taskKind;
                    trace.barcode = barcode ?? trace.barcode;
                    trace.manage_id = manageId ?? trace.manage_id;
                    trace.plc_scan_at_local = plcScanAtLocal ?? trace.plc_scan_at_local;
                    trace.plc_scan_device = plcScanDevice ?? trace.plc_scan_device;
                    trace.wms_received_at_local = wmsReceivedAtLocal ?? trace.wms_received_at_local;
                    trace.updated_at_utc = DateTime.UtcNow;
                    await database.From<business_flow_trace>().Update(trace);
                }
            }
            catch
            {
                // 追溯辅助留痕失败不得阻塞主业务入库/出库建单
            }
        }




        /*
         * 实现 Kean.Domain.Interface.RemoteClients.IWmsClient.InsertIO_CONTROL_HIS 方法
         */
        public Task<int> InsertIO_CONTROL_HIS(JObject parameter) => ArchiveTask(parameter.Value<int>("CONTROL_ID"));

        /// <summary>
        /// 把 IO_CONTROL 当前行记到 IO_CONTROL_HIS。历史表以 CONTROL_ID 为主键：已有就覆盖，所以完成、异常完成先后各归档一次也只留一行。
        /// 开始时间 = 接单时间，结束时间 = 写 900 / 999 的时刻；历史表的时间列是文本，固定写 yyyy-MM-dd HH:mm:ss，日报和业务留痕按它解析
        /// </summary>
        private async Task<int> ArchiveTask(int id, string cancelledBy = null)
        {
            var task = await database.From<IO_CONTROL>().Where(c => c.CONTROL_ID == id).Single();
            if (task == null)
            {
                return 0;
            }
            var remark = task.CONTROL_REMARK;
            if (!string.IsNullOrEmpty(cancelledBy))
            {
                remark = (string.IsNullOrWhiteSpace(remark) || remark == "-" ? "" : remark + "；") + "取消人：" + cancelledBy;
            }
            await database.From<IO_CONTROL_HIS>().Where(c => c.CONTROL_ID == id).Delete();
            await database.From<IO_CONTROL_HIS>()
                .Add(new()
                {
                    CONTROL_ID = task.CONTROL_ID,
                    RELATIVE_CONTROL_ID = task.RELATIVE_CONTROL_ID,
                    MANAGE_ID = task.MANAGE_ID,
                    STOCK_BARCODE = task.STOCK_BARCODE,
                    MANAGE_TASK_TYPE = task.MANAGE_TASK_TYPE,
                    CONTROL_TASK_TYPE = task.CONTROL_TASK_TYPE,
                    CONTROL_TASK_LEVEL = task.CONTROL_TASK_LEVEL,
                    START_WAREHOUSE_CODE = task.START_WAREHOUSE_CODE,
                    START_DEVICE_CODE = task.START_DEVICE_CODE,
                    END_WAREHOUSE_CODE = task.END_WAREHOUSE_CODE,
                    END_DEVICE_CODE = task.END_DEVICE_CODE,
                    PRE_CONTROL_STATUS = task.PRE_CONTROL_STATUS,
                    CONTROL_STATUS = task.CONTROL_STATUS,
                    ERROR_TEXT = task.ERROR_TEXT,
                    CONTROL_BEGIN_TIME = task.CONTROL_BEGIN_TIME?.ToString("yyyy-MM-dd HH:mm:ss"),
                    CONTROL_END_TIME = task.CONTROL_END_TIME?.ToString("yyyy-MM-dd HH:mm:ss"),
                    CONTROL_REMARK = remark,
                    CONTROL_BATCH = task.CONTROL_BATCH,
                    GOODS_BARCODE = task.GOODS_BARCODE,
                    DEVICE_CODE = task.DEVICE_CODE,
                    MATERIALNAME = task.MATERIALNAME,
                    INTERFACE1 = task.INTERFACE1,
                    INTERFACE2 = "-"
                });
            return 1;
        }
    }
}
