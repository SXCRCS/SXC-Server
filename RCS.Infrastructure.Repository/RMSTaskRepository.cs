using AutoMapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Ocsp;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using static Org.BouncyCastle.Crypto.Engines.SM2Engine;
using static System.Collections.Specialized.BitVector32;
//using static System.Runtime.InteropServices.JavaScript.JSType;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 设备仓库
    /// </summary>
    public class RMSTaskRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库

    ) : Domain.Device.Repositories.IRMSTaskRepository
    {
        //减少GC 回收操作
        public static readonly HashSet<string> EmptyStringHashSet = new HashSet<string>();

        /*
         * KUn WCS
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevices 方法
         */
        public async Task<IEnumerable<RMSTasks>> GetDevices()
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Select());
        }






        /// <summary>
        /// 获取当前车有没有避让任务
        /// Update KUn 2.0
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>

        public async Task<IEnumerable<RMSTasks>> GetAvoidtask(RMSTasks rMSTasks)
        {

            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => ((a.pallet_barcode == rMSTasks.Rms_no.ToString() && a.Relative_task_no == -1) || (a.task_kind >= 90 && a.Rms_no == rMSTasks.Rms_no)) && a.Task_no != rMSTasks.Task_no).Select());

        }


        /// <summary>
        /// 取出避让任务的原任务
        /// </summary>
        /// <param name="rmsTasks"></param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetAvoidtaskOrigin(RMSTasks rmsTasks)
        {
            if (rmsTasks == null || string.IsNullOrEmpty(rmsTasks.origin_pallet_barcode))
            {
                return new List<RMSTasks>();
            }

            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.pallet_barcode == rmsTasks.origin_pallet_barcode).Select()).ToList() ;
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.pallet_barcode == rmsTasks.origin_pallet_barcode).Select()) ;

        }





        /*
         * 取出当前货位组对应的起点终点的所有任务
         * Update KUn 2.0
         * kkkkkkkkkkkkkkkkkkkkkkkk
         */

        public async Task<List<RMSTasks>> GetAllTaskSameGroup(string strSameGroup)
        {
            //var uniqueCodes = new HashSet<string>(strSameGroup.Split(';', StringSplitOptions.RemoveEmptyEntries));
            //strSameGroup = string.Join(";", uniqueCodes);
            //var cellCodes = strSameGroup.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            //var cellCodes = !string.IsNullOrWhiteSpace(strSameGroup)? new HashSet<string>(strSameGroup.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToList()
            //                                              : new List<string>();
            //dapper 检索不了HashSet
            var cellCodeSet = string.IsNullOrWhiteSpace(strSameGroup) ? EmptyStringHashSet : new HashSet<string>(strSameGroup.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));

            //if (cellCodeSet?.Any() ?? false)
            //{

            //    //cellCodeSet.Contains(a.Start_cell ?? "") || cellCodeSet.Contains(a.End_Cell ?? "");
            //    //new[] { a.Start_cell ?? "", a.End_Cell ?? "" }.Any(cellCodeSet.Contains)   
            //    return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => new[] { a.Start_cell, a.End_Cell }.Any(cellCodeSet.Contains)).Select());
            //    //var cellCodeSetLast = cellCodeSet.ToArray();
            //    //return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => cellCodeSetLast.Contains(a.Start_cell ?? "") || cellCodeSetLast.Contains(a.End_Cell ?? "")).Select());
            //}
            //else
            //{
            //    return new List<RMSTasks>();
            //}
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => cellCodeSet.Contains(a.Start_cell) || cellCodeSet.Contains(a.End_Cell)).Select());

        }

        /**
         * update KUn 2.0
         * 取出当前货位组对应的起点终点的所有任务 除去自己
         * 
         */
        public async Task<List<RMSTasks>> GetAllTaskSameGroupExceptSelf(string strSameGroup, RMSTasks task)
        {
            var cellCodeSet = string.IsNullOrWhiteSpace(strSameGroup) ? EmptyStringHashSet : new HashSet<string>(strSameGroup.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()));
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a =>( cellCodeSet.Contains(a.Start_cell) || cellCodeSet.Contains(a.End_Cell))&& a.Task_no != task.Task_no).Select());

        }







        /// <summary>
        /// 取出当前string 类型中对应的起点终点对应的所有任务
        /// </summary>
        /// <param name="groupOtherCellsCode"></param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetAllTaskOtherCellHaveTask(string groupOtherCellsCode)
        {
            var uniqueCodes = new HashSet<string>(groupOtherCellsCode.Split(';', StringSplitOptions.RemoveEmptyEntries));
            groupOtherCellsCode = string.Join(";", uniqueCodes);
            var cellCodes = groupOtherCellsCode.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => cellCodes.Contains(a.Start_cell) || cellCodes.Contains(a.End_Cell)).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => cellCodes.Contains(a.Start_cell) || cellCodes.Contains(a.End_Cell)).Select());
        }


        /// <summary>
        /// 找出未分车的任务
        /// </summary>
        /// <returns></returns>

        public async Task<IEnumerable<RMSTasks>> GetAllNotBusyTasK()
        {

            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_Id == 0).Select());

        }



        /// <summary>
        /// Update KUn 3.0
        /// 取出当前层所有任务
        /// </summary>
        /// <param name="intlayer"></param>
        /// <returns></returns>
        public async Task<IEnumerable<RMSTasks>> GetAllOutTasK(int intlayer)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Start_Z == intlayer).Select());
        }

        public async Task<IEnumerable<RMSTasks>> GetAllOutTasKWaitCar(int intlayer)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Start_Z == intlayer &&a.Rms_Id ==0&&a.Rms_no ==0).Select());
        }
        public async Task<IEnumerable<RMSTasks>> GetAllJustOutTasK(int intlayer)
        {

            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Start_Z == intlayer && a.task_kind != 1).Select());
        }




        public async Task<IEnumerable<RMSTasks>> GetAllIntTasK(int intlayer)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Start_Z == intlayer && a.task_kind == 1).Select());
        }







        /// <summary>
        /// 正在往当前充电位走的任务
        /// </summary>
        /// <param name="charingStation"></param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> SelectAllChargingTask(string charingStation)
        {

            var uniqueCodes = new HashSet<string>(charingStation.Split(';', StringSplitOptions.RemoveEmptyEntries));
            var strSameGroup = string.Join(";", uniqueCodes);
            var cellCodes = strSameGroup.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => cellCodes.Contains(a.End_Cell) || cellCodes.Contains(a.Start_cell)).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => cellCodes.Contains(a.End_Cell) || cellCodes.Contains(a.Start_cell)).Select());
        }










        /* 
         * 
         * 
         * 当前层被选中的车
         * 
         * 
         */

        public async Task<IEnumerable<RMSTasks>> GetAllBusyTasK(int intLayer)
        {

            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_Id != 0 && a.Start_Z == intLayer).Select());

        }



        public async Task<IEnumerable<RMSTasks>> GetOriPalletTask(int intLayer)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_Id != 0 && a.Start_Z == intLayer).Select());
        }










        public async Task<List<RMSTasks>> GetTaskExceptSelf(int intRmsid, long taskNo)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_Id == intRmsid && a.Task_no != taskNo && (a.status == 3 || a.status == 4)).Select()).ToList();

        }





        /// <summary>
        /// 取出类型小于5的所有任务
        /// </summary>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetAllBusyTasKLittleThan5(int intLayer)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.task_kind <= 5 && a.Start_Z == intLayer).Select()).ToList();
        }







        /// <summary>
        /// 有没有任务终点是到这的任务
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        public async Task<IEnumerable<RMSTasks>> SelectEndCellTasK(string cell)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.End_Cell == cell).Select());

        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.SelectAnotherAvoid 方法
         */
        public async Task<List<RMSTasks>> SelectAnotherAvoid(string oriPallbarcode)
        {
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.origin_pallet_barcode == oriPallbarcode).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.origin_pallet_barcode == oriPallbarcode).Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.SelecTaskByPalletBarcode 方法
         */
        public async Task<List<RMSTasks>> SelecTaskByPalletBarcode(string Pallbarcode)
        {
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.pallet_barcode == Pallbarcode).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.pallet_barcode == Pallbarcode).Select());
        }








        /// <summary>
        /// Update KUn 3.0 取出 RMS_Task 所有任务 
        /// </summary>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetDevicesList()
        {
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Select());
        }


        /// <summary>
        /// Update KUn 2.0
        /// 任务状态
        /// 0- 任务初始化
        /// 2 - 小车取货
        /// 4 - 小车放货
        /// 5-已经生成放货指令
        /// 999 - 任务完成
        /// 
        /// 取出下列任务
        ///  1- 小车导航去起点
        ///  3 - 小车导航去终点
        ///  600 - 未送货的任务 取消该车辆 重新进行分车
        ///  900 - 任务取消
        /// </summary>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetTaskList()
        {
            //var a = await database.From<rms_tasks>().Where(a => a.status != 999 && a.status != 0 && a.status != 2 && a.status != 4).Select();
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.status != 999 && a.status != 0 && a.status != 2 && a.status != 4).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.status != 999 && a.status != 0 && a.status != 2 && a.status != 4).Select());
        }





        public async Task<List<RMSTasks>> GetDevicesCompleteList()
        {

            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.status == 999).Select()).ToList();

        }

        /// <summary>
        /// UPK1D
        /// Update for KUn 20251217
        /// 取出任务状态是0的所有任务
        /// </summary>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetDevicesSelectRMSList()
        {
            #region    测试代码
            //var res = await database.From<rms_tasks>().Where(a => a.status == 0).Select();
            //var cc = res.GetType().FullName;
            //var cc3 = res.GetType().GetMethods();
            //for (int i = 0; i < Math.Min(10, cc3.Length); i++)
            //{
            //    MethodInfo method = cc3[i];
            //    var name = method.Name;
            //}
            //var c = mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.status == 0).Select());
            //var cc1 = c.GetType().FullName;
            #endregion

            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.status == 0).Select());

            #region   优化前的写法
            //多创建个AutoMapper 会返回「延迟枚举器」 没啥影响  测试几十万条数据遍历时间是一致的
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.status == 0).Select()).ToList();

            #endregion
        }

        public async Task<List<RMSTasks>> GetUpAndDownRMSList()
        {

            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.status == 2 || a.status == 4).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.status == 2 || a.status == 4).Select());
        }







        /// <summary>
        /// 取出所有有避让任务的四向车
        /// </summary>
        /// <param name="thisLianRms"></param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetAllVehicalHas100(string thisLianRms)
        {
            var uniqueCodes = new HashSet<string>(thisLianRms.Split(';', StringSplitOptions.RemoveEmptyEntries));
            thisLianRms = string.Join(";", uniqueCodes);
            var Rmsno = thisLianRms.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();

            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => Rmsno.Contains(a.Rms_no.ToString()) && a.pallet_barcode == a.Rms_no.ToString()).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => Rmsno.Contains(a.Rms_no.ToString()) && a.pallet_barcode == a.Rms_no.ToString()).Select());

        }




        /*
         * 获取当前车号任务得集合
         * Update KUn   2.0
         */
        public async Task<List<RMSTasks>> GetCurrentVehicleTask(int intVehicleNo)
        {

            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a=>a.Rms_Id == intVehicleNo || a.Rms_no == intVehicleNo).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_Id == intVehicleNo || a.Rms_no == intVehicleNo).Select());

        }
        /// <summary>
        /// 取出当前任务   没分车的当前任务
        /// Update KUn 2.0
        /// 取出当前没分车的任务
        /// </summary>
        /// <param name="TaskID"></param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetSpecialTaslList(long TaskNo)
        {
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Task_no == TaskNo && (a.Rms_no == 0 || a.Rms_no == 1000) && a.Rms_Id == 0).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Task_no == TaskNo && (a.Rms_no == 0 || a.Rms_no == 1000) && a.Rms_Id == 0).Select());
        }















        /// <summary>
        /// 通过车号找出当前已经分车的任务Kevin
        /// Update KUn 2.0 通过车号选出已经分车的任务
        /// </summary>
        /// <param name="rms"></param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetRmsTask(Rms_vehicles rms)
        {
            //Rms_no 是四向车编号
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_no == rms.rms_id).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_no == rms.rms_id).Select());
        }

        /// <summary>
        /// Update KUn 2.0
        /// 取出当前车号对应的任务
        /// </summary>
        /// <param name="rms"></param>
        /// <returns></returns>
        public async Task<int> GeVehicleNumberTask(Rms_vehicles rms)
        {

            return (await database.From<rms_tasks>().Where(a => a.Rms_no == rms.rms_id).Single(a => new { Count =Function.Count(a.Task_no)})).Count;
        }






        /// <summary>
        /// 根据当前任务号 查出没分车的任务信息  2.0
        /// </summary>
        /// <param name="longTaskNo">任务号（WCS的任务号）</param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> CheckVehical(long longTaskNo)
        {
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Task_no == longTaskNo && ( a.Rms_no ==0 || a.Rms_no==1000)).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Task_no == longTaskNo && (a.Rms_no == 0 || a.Rms_no == 1000)).Select());
        }



        /// <summary>
        /// 修改大任务发送时间
        /// </summary>
        /// <param name="longTaskNo"></param>
        /// <returns></returns>
        public async Task RmsTaskRunInstruction(long longTaskNo)
        {
            await database.From<rms_tasks>()
                .Where(t => t.Task_no == longTaskNo)
                .Update(new
                {
                    start_time = DateTime.Now
                });
        }







        /// <summary>
        /// 通过大任务号取出当前任务 
        /// Update KUn 2.0 
        /// </summary>
        /// <param name="intTaskNo"></param>
        /// <returns></returns>
        public async Task<RMSTasks> GetRmsTaskByTaskNo(long intTaskNo)
        {

            //  return mapper.Map< IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Select()).AsQueryable().Where(a => a.Task_no == intTaskNo).First();
            return mapper.Map<RMSTasks>(await database.From<rms_tasks>().Where(a => a.Task_no == intTaskNo).Single());

        }

        /// <summary>
        /// 修改任务状态和任务错误 执行逻辑
        /// Update KUn 2.0
        /// </summary>
        /// <param name="taskId"></param>
        /// <param name="intUpdateNumberF"></param>
        /// <param name="intUpdateNumber2"></param>
        /// <returns></returns>
        public async Task<bool> updateRmsStatus(RMSTasks taskId, int intUpdateNumberF, int intUpdateNumber2)
        {
            var num = await database.From<rms_tasks>().Where(s => s.Task_id == taskId.Task_id)
                .Update(new { status = intUpdateNumberF, Error_SplitStatus = intUpdateNumber2 });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;
        }


        public async Task<bool> updateRmsStatusAndStartTesting(RMSTasks taskId, string strStart, int status)
        {

            var num = await database.From<rms_tasks>().Where(s => s.Task_id == taskId.Task_id)
                   .Update(new { Start_cell = strStart, status = status });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }

        public async Task<bool> updateRmsStartTesting(RMSTasks taskId, string strStart)
        {

            var num = await database.From<rms_tasks>().Where(s => s.Task_id == taskId.Task_id)
                      .Update(new { Start_cell = strStart});
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }


        //public async Task<bool> updateRmsLastRmsHandleTime(RMSTasks task)
        //{
        //    var num = await database.From<rms_tasks>().Where(s => s.Task_id == task.Task_id  )
        //                  .Update(new { LastRmsHandleTime = task.LastRmsHandleTime });
        //    bool result = false;
        //    if (num != 0)
        //    {
        //        result = true;
        //    }
        //    return result;

        //}


        /// <summary>
        /// 2.同时修改对应大任务状态为 0  选中车号清 0
        /// </summary>
        /// <param name="taskno"></param>
        /// <returns></returns>
        public async Task<bool> updateRmsStatusAndClearVehicalNo(long taskno)
        {

            var num = await database.From<rms_tasks>().Where(s => s.Task_no == taskno)
                  .Update(new { status = 0, Rms_Id = 0, Rms_no = 0 });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }







        /// <summary>
        /// Update KUn 2.0通过TaskID修改任务状态
        /// </summary> 
        /// <param name="taskId"></param>
        /// <returns></returns>

        public async Task<bool> updateRmsStatus(RMSTasks taskId)
        {
            var num = await database.From<rms_tasks>().Where(s => s.Task_id == taskId.Task_id && s.status != taskId.status)
                .Update(new { status = taskId.status });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;
        }
        public async Task<bool> updateRmsStatusBayHand(long taskId, int status)
        {
            var num = await database.From<rms_tasks>().Where(s => s.Task_no == taskId)
                    .Update(new { status = status });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }

        public async Task<bool> updateRmsStatusAndCancle(RMSTasks taskId)
        {

            var num = await database.From<rms_tasks>().Where(s => s.Task_id == taskId.Task_id)
                  .Update(new { status = taskId.status, CannelVehical = taskId.Rms_Id });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }





        /// <summary>
        /// 换层出车应答锁
        /// </summary>
        /// <param name="taskNo"></param>
        /// <returns></returns>
        public async Task<bool> updateChangerLayerLockedOut(long taskNo)
        {
            var num = await database.From<rms_tasks>().Where(s => s.Task_no == taskNo)
                   .Update(new { ChangerLayerLockedOut = 6 });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }

        /// <summary>
        /// 换层入车锁
        /// </summary>
        /// <param name="taskNo"></param>
        /// <returns></returns>
        public async Task<bool> updateChangerLayerLockedIn(long taskNo)
        {
            var num = await database.From<rms_tasks>().Where(s => s.Task_no == taskNo)
                     .Update(new { ChangerLayerLockedOut = 5 });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }



        /// <summary>
        /// 删除任务 
        /// 当前车号的避让任务 状态修改为900
        /// </summary>
        /// <param name="intStatus"></param>
        /// <param name="strPalletBarcode"></param>
        /// <param name="intRmsNo"></param>
        /// <returns></returns>
        public async Task<bool> updateRmsStatusByRmsNoAndBarcode(int intStatus, int intRmsNo)
        {
            var num = await database.From<rms_tasks>().Where(s => s.pallet_barcode == s.Rms_no.ToString() && s.Rms_no == intRmsNo)
                   .Update(new { status = intStatus });
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;



        }











        /// <summary>
        /// 更新大任务的起始时间
        /// </summary>
        /// <param name="taskId"></param>
        /// <returns></returns>
        public async Task<bool> updateRmsStartTime(int TaskNo, DateTime start_time)
        {

            var num = await database.From<rms_tasks>().Where(s => s.Task_no == TaskNo)
                    .Update(new { start_time = start_time });
            //     database.Save();
            bool result = false;
            if (num != 0)
            {
                result = true;
            }
            return result;

        }

        /// <summary>
        /// 保存方法加了  修改任务提示备注
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> UpdateAsyncRemark(RMSTasks task)
        {
            if (task == null)
            {
                return false;
            }
            var remarkValue = task.remark?.ToString() ?? "-";
            var id = await database.From<rms_tasks>()
                    .Where(d => d.Task_no == task.Task_no && d.remark != task.remark)
                    .Update(new
                    {
                        //remark = string.IsNullOrEmpty(task.remark.ToString())? string.Empty: task.remark
                        //remark = task.remark?.ToString() ?? string.Empty
                        remark = remarkValue

                    });





            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }



        /*
         * 根据版本号更新rms_tasks 的 remark  Update KUn
         * 2.0
         * 
         */
        public async Task<bool> UpdateRmstaskRemark(RMSTasks task, string Origuid, string newGuid,string remark)
        {
            if (task == null)
            {
                return false;
            }
            //var remarkValue = task.remark?.ToString() ?? "-";
            var remarkValue = string.IsNullOrWhiteSpace(remark) ? "-" : remark.ToString();
            var id = await database.From<rms_tasks>()
                    .Where(d => d.Task_no == task.Task_no && d.remark != remarkValue && d.remarkGuid == Origuid)
                    .Update(new
                    {
                        remark = remarkValue,
                        remarkGuid = newGuid
                    });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }


        /*
         *  RmsTask中的remark的Guid
         *  Update Kun 2.0
         */
        public async Task<string> GetGuid(RMSTasks task)
        {
            if (task == null)
            {
                return string.Empty;
            }
            //var remarkGuid = (await database.From<rms_tasks>().Where(a => a.Task_no == task.Task_no).Select(a => new { a.remarkGuid })).Select(a => { string GuidNew = a.GuidNew; return GuidNew; });
            var remarkGuid = (await database.From<rms_tasks>().Where(a => a.Task_no == task.Task_no).Select(i => new
            {
                xxx = i.remarkGuid
            }));
            //var back = remarkGuid?.FirstOrDefault() ?? string.Empty;
            var back ="-";
            foreach (var item in remarkGuid)
            {
                back = item.xxx;
            }
            
            return back;
        }




        /// <summary>
        /// 更新避让次数
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> UpdateBrBackCount(RMSTasks task)
        {
            var id = await database.From<rms_tasks>()
                        .Where(d => d.Task_no == task.Task_no)
                        .Update(new
                        {
                            br_back = task.br_back
                        });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }


        }


        /// <summary>
        /// Update KUn 2.0修改异常任务标识  和 状态  提示当前任务异常
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>

        public async Task<bool> UpdateRemarkAndErrorSplit(RMSTasks task)
        {

            var id = await database.From<rms_tasks>()
                   .Where(d => d.Task_no == task.Task_no)
                   .Update(new
                   {
                       //remark = string.IsNullOrEmpty(task.remark.ToString()) ? string.Empty : task.remark,
                       remark = task.remark?.ToString() ?? "-",
                       status = task.status,
                       Error_SplitStatus = task.Error_SplitStatus
                   });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }


        }




        public async Task<bool> UpdateRemarkAndErrorSplitOnly(RMSTasks task)
        {

            var id = await database.From<rms_tasks>()
                      .Where(d => d.Task_no == task.Task_no)
                      .Update(new
                      {
                          //remark = string.IsNullOrEmpty(task.remark.ToString()) ? string.Empty : task.remark,
                          remark = task.remark?.ToString() ?? string.Empty,
                          Error_SplitStatus = task.Error_SplitStatus
                      });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }








        /// <summary>
        /// 修改任务的优先级
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> UpdateAsyncTaskLevel(RMSTasks task)
        {
            var id = await database.From<rms_tasks>()
                       .Where(d => d.Task_no == task.Task_no)
                       .Update(new
                       {
                           task_level = task.task_level,
                       });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }

        }


        /// <summary>
        /// 修改错误标识
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> UpdatErrorSplitStatus(RMSTasks task)
        {
            var id = await database.From<rms_tasks>()
                        .Where(d => d.Task_no == task.Task_no)
                        .Update(new
                        {
                            Error_SplitStatus = task.Error_SplitStatus
                        });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }

        }








        public async Task<bool> UpdateAsyncTaskLevelAndReamrk(RMSTasks task)
        {
            var id = await database.From<rms_tasks>()
                       .Where(d => d.Task_no == task.Task_no)
                       .Update(new
                       {
                           task_level = task.task_level,
                           remark = task.remark,
                       });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }

        }


        /// <summary>
        /// 修改错误信息 和 备注
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> UpdateErrorAndReamrk(RMSTasks task)
        {

            var id = await database.From<rms_tasks>()
                          .Where(d => d.Task_no == task.Task_no)
                          .Update(new
                          {
                              Error_SplitStatus = task.Error_SplitStatus,
                              remark = task.remark
                          });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }


        /// <summary>
        /// Update KUn 2.0 统一更新提示信息和错误编码
        /// </summary>
        /// <param name="task"></param>
        /// <param name="oriGuid"></param>
        /// <param name="newGuid"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRmstaskRemarkAndError(RMSTasks task, string oriGuid, string newGuid,string remark)
        {
            var id = await database.From<rms_tasks>()
                             .Where(d => d.Task_no == task.Task_no && d.remark != remark && d.remarkGuid == oriGuid)
                             .Update(new
                             {
                                 Error_SplitStatus = task.Error_SplitStatus,
                                 remark = remark,
                                 remarkGuid = newGuid
                             });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }

        }





        /// <summary>
        /// 选车完成 更新 状态 1  车号  备注
        /// Update KUn 2.0  字段类型匹配对过了
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        public async Task<bool> AlreadSelectRmsUpdate(RMSTasks rMSTasks)
        {
            var id = await database.From<rms_tasks>()
                        .Where(d => d.Task_no == rMSTasks.Task_no)
                        .Update(new
                        {
                            status = rMSTasks.status,
                            Rms_Id = rMSTasks.Rms_Id,
                            Rms_no = rMSTasks.Rms_no,
                            remark = rMSTasks.remark,
                            update_time = rMSTasks.update_time
                        });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 更新当前位置和状态 还有备注
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        public async Task<bool> RmsUpdateCurrentL(RMSTasks rMSTasks)
        {
            var id = await database.From<rms_tasks>()
                        .Where(d => d.Task_no == rMSTasks.Task_no)
                        .Update(new
                        {
                            status = rMSTasks.status,
                            Current_Cell = rMSTasks.Current_Cell,
                            remark = rMSTasks.remark,
                            update_time = rMSTasks.update_time
                        });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }



        public async Task<bool> UpdateAsyncTaskFlag(RMSTasks task, int flag)
        {
            var id = await database.From<rms_tasks>()
                       .Where(d => d.Task_no == task.Task_no)
                       .Update(new
                       {
                           wms_flag = flag,
                       });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }

        }

        /// <summary>
        /// 更新避让次数
        /// </summary>
        /// <param name="Task_id"></param>
        /// <param name="intBrCount"></param>
        /// <returns></returns>
        public async Task<bool> UpdateAsyncBrBack(long taskNo, int intBrCount)
        {
            var id = await database.From<rms_tasks>()
                          .Where(d => d.Task_no == taskNo)
                          .Update(new
                          {
                              br_back = intBrCount
                          });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }


        }





        /// <summary>
        /// 变更车辆更新当前任务的选车信息
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> UpdateAsyncRMSIDandNo(RMSTasks task)
        {
            var id = await database.From<rms_tasks>()
                       .Where(d => d.Task_no == task.Task_no)
                       .Update(new
                       {
                           remark = task.remark,
                           Rms_no = task.Rms_no,
                           Rms_Id = task.Rms_Id
                       });

            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }
        }

        /// <summary>
        /// 修改车步骤
        /// Update KUn 2.0
        /// </summary>
        /// <param name="taskNo"></param>
        /// <param name="intStatus"></param>
        /// <param name="intVehicle"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRmstaskStep(long taskNo, int intStatus, int intVehicle)
        {
            string strRemark = "人工强制修改步骤,操作日志记录账号";
            var id = 0;
            if (intVehicle!=0)
            {
                id = await database.From<rms_tasks>()
                             .Where(d => d.Task_no == taskNo)
                             .Update(new
                             {
                                 remark = strRemark,
                                 status = intStatus
                             });
            }
            else
            {
                 id = await database.From<rms_tasks>()
                              .Where(d => d.Task_no == taskNo)
                              .Update(new
                              {
                                  remark = strRemark,
                                  Rms_no = intVehicle,
                                  Rms_Id = intVehicle,
                                  status = intStatus
                              });
            }
                

            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }


        }










        public async Task<int> DeleteRmsTask(RMSTasks task)
        {
            var boolR = await database.From<rms_tasks>().Where(p => p.Task_no == task.Task_no).Delete();
            return boolR;
        }


        public async Task<int> DeleteRmsTaskByTaskNo(long taskNo)
        {
            var boolR = await database.From<rms_tasks>().Where(p => p.Task_no == taskNo).Delete();
            return boolR;


        }




        /// <summary>
        /// 返回有没有当前终点的所有任务
        /// </summary>
        /// <param name="EndCell"></param>
        /// <returns></returns>
        public async Task<IEnumerable<RMSTasks>> GetRMSTasks(string EndCell)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.End_Cell == EndCell).Select());
        }
        /// <summary>
        /// 判断有没有当前起点的Rms的入库任务 并且  没有选车的
        /// </summary>
        /// <param name="startCell"></param>
        /// <returns></returns>
        public async Task<RMSTasks> GetRMSTasksStart(string startCell)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Start_cell == startCell && (a.Rms_no == 0 || a.Rms_no == 1000) && a.Rms_Id == 0 && a.status == 0).Select()).FirstOrDefault();
        }

        /// <summary>
        /// 查出起点是当前起点没分车的任务
        /// </summary>
        /// <param name="startCell"></param>
        /// <returns></returns>
        public async Task<IEnumerable<RMSTasks>> GetRMSTasksStartCount(string startCell)
        {
            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Start_cell == startCell && (a.Rms_no == 0 || a.Rms_no == 1000) && a.Rms_Id == 0 && a.status == 0).Select());
        }

        /// <summary>
        /// 判断四向车是否有避让任务Kevin
        /// </summary>
        /// <param name="startCell"></param>
        /// <returns></returns>
        public async Task<IEnumerable<RMSTasks>> GetRMSTaskAlreadyHaveAviod(string rmsNo)
        {

            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.pallet_barcode == rmsNo).Select());
        }
        /// <summary>
        /// 通过大任务号查询出当前的大任务
        /// </summary>
        /// <param name="rmsTaskNo"></param>
        /// <returns></returns>

        public async Task<IEnumerable<RMSTasks>> GetRMSTaskNoAlreadyExist(long rmsTaskNo)
        {

            return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Task_no == rmsTaskNo).Select());
        }


        /// <summary>
        /// Update KUn 3.0
        /// 需要测试？？？？？
        /// 通过大任务号 查询对应的任务
        /// </summary>
        /// <param name="rmsTaskNo"></param>
        /// <returns></returns>
        public async Task<RMSTasks> GetRMSTaskNo(long rmsTaskNo)
        {

            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Task_no == rmsTaskNo).Select()).FirstOrDefault();
            return mapper.Map<RMSTasks>(await database.From<rms_tasks>().Where(a => a.Task_no == rmsTaskNo).Single());
        }



        /// <summary>
        /// 创建新的RMS指令 Kevinn
        /// Update KUn 2.0 remarkGuid
        /// </summary>
        /// <param name="bean"></param>
        /// <returns></returns>
        public async Task<bool> RMSInsertNewTask(RMSTasks rMSTasks)
        {
            try
            {
                var entity = mapper.Map<rms_tasks>(rMSTasks);
                entity.Task_no = rMSTasks.Task_no;
                entity.Relative_task_no = rMSTasks.Relative_task_no;
                entity.Start_Device = rMSTasks.Start_Device;
                entity.End_Device = rMSTasks.End_Device;
                entity.Start_cell = rMSTasks.Start_cell;
                entity.End_Cell = rMSTasks.End_Cell;
                entity.Current_Cell = rMSTasks.Current_Cell;
                entity.Rms_Id = rMSTasks.Rms_Id;
                entity.Rms_no = rMSTasks.Rms_no;
                entity.pallet_barcode = rMSTasks.pallet_barcode;
                entity.status = rMSTasks.status;
                entity.origin_pallet_barcode = rMSTasks.origin_pallet_barcode;
                entity.deal_flag = rMSTasks.deal_flag;
                entity.task_level = rMSTasks.task_level;
                entity.remark = rMSTasks.remark;
                entity.task_kind = rMSTasks.task_kind;
                entity.br_back = (int)rMSTasks.br_back;
                entity.create_time = rMSTasks.create_time;
                entity.Start_Z = rMSTasks.Start_Z;
                entity.End_Z = rMSTasks.End_Z;
                entity.Error_SplitStatus = rMSTasks.Error_SplitStatus;
                entity.remarkGuid = "-";

                var id = await database.From<rms_tasks>().Add(entity);
                if (id != null)
                {
                    return true;
                }
                else
                {
                    return false;
                }
            }
            catch (Exception ex)
            {

                throw;
            }
           

        }
        /// <summary>
        /// 从T_DEVICE_TASK 表中插入大任务
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        public async Task<bool> RMSInsertDeviceTask(RMSTasks rMSTasks)
        {
            var entity = mapper.Map<rms_tasks>(rMSTasks);
            entity.Task_no = rMSTasks.Task_no;
            entity.Relative_task_no = rMSTasks.Relative_task_no;
            entity.Start_Device = rMSTasks.Start_Device;
            entity.End_Device = rMSTasks.End_Device;
            entity.Start_cell = rMSTasks.Start_cell;
            entity.End_Cell = rMSTasks.End_Cell;
            entity.Current_Cell = rMSTasks.Current_Cell;
            entity.Rms_Id = rMSTasks.Rms_Id;
            entity.Rms_no = rMSTasks.Rms_no;
            entity.pallet_barcode = rMSTasks.pallet_barcode;
            entity.status = rMSTasks.status;
            entity.task_level = rMSTasks.task_level;
            entity.task_kind = rMSTasks.task_kind;
            entity.br_back = (int)rMSTasks.br_back;
            entity.create_time = (DateTime)rMSTasks.create_time;
            entity.Start_Z = rMSTasks.Start_Z;
            entity.End_Z = rMSTasks.End_Z;
            entity.Error_SplitStatus = rMSTasks.Error_SplitStatus;
            entity.remark = "-";
            entity.remarkGuid = "-";
            var id = await database.From<rms_tasks>().Add(entity);
            //database.Save();
            if (id != null)
            {
                return true;
            }
            else
            {
                return false;
            }


        }


        /// <summary>
        /// 通过车号找出当前已经分车的任务
        /// </summary>
        /// <param name="rms"></param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetRmsTaskFromNo(int intRmsNo)
        {
            //Rms_no 是四向车编号
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_no == intRmsNo).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_no == intRmsNo).Select());
        }



        /// <summary>
        /// 找出当前车的避让任务
        /// </summary>
        /// <param name="intRmsNo"></param>
        /// <returns></returns>
        public async Task<List<RMSTasks>> GetRmsAvoidTaskByVheNO(int intRmsNo)
        {
            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_no == intRmsNo && a.task_kind == 100).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.Rms_no == intRmsNo && a.task_kind == 100).Select());
        }





        /// <summary>
        /// 通过当前层获取当前层的所有出库任务
        /// </summary>
        /// <param name="intLayer"></param>
        /// <returns></returns>

        public async Task<List<RMSTasks>> SelectTaskCountByLayer(int intLayer)
        {

            //return mapper.Map<IEnumerable<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.End_Z == intLayer && a.task_kind == 2).Select()).ToList();
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.End_Z == intLayer && a.task_kind == 2).Select());

        }

        /*
         * 通过层获取当前层 和 任务类型 
         * 取出对应到四向车的任务的集合
         * Update KUn 2.0 
         * 
         */

        public async Task<List<RMSTasks>> AllInboundTaskThroughLayers(int intLayer, int intTaskKind)
        {

            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.End_Z == intLayer && a.task_kind == intTaskKind).Select());

        }




        /*
         * 当前层已经选车的任务 
         * 根据对应的任务类型  和  当前层
         * 
         */

        public async Task<List<RMSTasks>> AllSelectCarTaskThroughLayers(int intLayer, int intTaskKind)
        {
            return mapper.Map<List<RMSTasks>>(await database.From<rms_tasks>().Where(a => a.End_Z == intLayer && a.task_kind == intTaskKind && (a.Rms_Id != 0 || a.Rms_no != 0)).Select());

        }

        /*
         * Update KUn 2.0
         * 到达当前终点的任务步骤执行大于等于3的数量
         */
        public async Task<int> taskEndpointsArrHere(params string[] endCell)
        {
            string joinedStr = string.Join(";", endCell);
            var taskCount = await database.From<rms_tasks>().Where(a => a.End_Cell.Contains(joinedStr) && a.status >= 3).Single(i => new
            {
                count = Function.Count(i.Task_no)
            });
            return taskCount.count??0;
        }

        /*
        * Update KUn 2.0
        * 到达当前终点的任务步骤执行小于3的数量
        */
        public async Task<int> taskEndpointsArrHereUnderThree(params string[] endCell)
        {
            string joinedStr = string.Join(";", endCell);
            var taskCount = await database.From<rms_tasks>().Where(a => a.End_Cell.Contains(joinedStr) && a.status <= 3).Single(i => new
            {
                count = Function.Count(i.Task_no)
            });
            return taskCount.count ?? 0;
        }



    }
}
