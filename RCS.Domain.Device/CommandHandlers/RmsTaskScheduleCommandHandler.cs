using Dapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static Org.BouncyCastle.Math.EC.ECCurve;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 四向车大任务开始拆分 逻辑等
    /// </summary>
    public sealed class RmsTaskScheduleCommandHandler(
         ICommandBus commandBus,                       // 命令总线
        IServiceProvider serviceProvider,
        IRMSTaskRepository irmstaskRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        AStar astart,
        PLogicAlgorithm pLogicAlgorithm,
        ILogger<RmsTaskScheduleCommand> _logger,
        ICellCommonRepository cellCommonRepository,
        IRmsInstructionsRepository rmsInstructionsRepository,
        //IRMSTaskHisRepository rMSTaskHisRepository,
        CommonOption com,
        BiRang biRang,
        CGetInfo cGetInfo,
        IInstructionRepository instructionRepository,
        //IWcsDevieRepository wcsDevieRepository,
        //AutoBettey bettey,
        IDeviceRepository deviceRepository
    ) : CommandHandler<RmsTaskScheduleCommand>
    {


        ////全局锁
        private static readonly SemaphoreSlim _globalTaskLock = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim _globalTaskLock1 = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 任务相关 四向车任务开始
        /// 步骤1，3，600，900 
        /// Update KUng 2.0 ook
        /// </summary>
        public override async Task Handle(RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {
            // 加锁：确保任务处理的原子性
            await _globalTaskLock.WaitAsync(cancellationToken);
            //需要设计个携带规则 
            //1.如果是入库任务  强制限制 先找个出库任务先干 找不到在干入库

            try
            {
                

                #region 找出RMS任务列表中的所有的大任务 Ok
                //找出所有RMS对应的大任务  不区分任务状态的
                //List<RMSTasks> allRmsTask = (await irmstaskRepository.GetDevicesList()).Where(a=>a.status !=999 && a.status !=0 &&  a.status !=2 && a.status !=4).ToList();
                List<RMSTasks> allRmsTask = await irmstaskRepository.GetTaskList();
                List<RMSTasks> needToRemove = new();
                if (!allRmsTask.Any())
                {
                    return;
                }
               


                #endregion

                #region RMS 避让任务 1.先整避让任务  grab grab 
                //先处理避让任务和充电任务  避让和充电任务的任务类型是 100 和 99  按照时间 顺序排序 create_time 是创建任务的时间 99  97是充电开始  98 是充电结束
                //var brOrBatteyTaskList = allRmsTask.Where(a => a.task_kind == 100 || a.task_kind == 99|| a.task_kind == 98||a.task_kind == 97).OrderBy(a=>a.Task_no).ThenBy(a => a.create_time);

                //Update KUn 2.0 优化后的写法
                //var targetTaskKinds = new[] { 97, 98, 99, 100 };
                //用作膜运算
                var targetTaskKinds = new HashSet<int> { 97, 98, 99, 100 };
                var brOrBatteyTaskList = allRmsTask.Where(a => targetTaskKinds.Contains(a.task_kind)).OrderBy(a => a.Task_no).ThenBy(a => a.create_time);

                //判断取出的集合中是否有对应的避让或者充电任务
                if (brOrBatteyTaskList.Any() == true)
                {
                    foreach (var task in brOrBatteyTaskList)
                    {
                        //入参 是当前行
                        await DealOneTaskStatus(task, command, cancellationToken);
                    }

                }
                lock (allRmsTask)
                {
                    allRmsTask.RemoveAll(a => brOrBatteyTaskList.Contains(a));
                }
                   
                #endregion

                #region 2.处理入库和回库任务  
                //回库站台定义的想法 有空盘回库流程  这个空盘回库  不回 影响实料出库   你就说他该不该先走 说话！
                //四向车对应的都是坐标  坐标是Z-X—Y Z是层 X 是排 Y是列
                string rukuAndHuiku = com.rukuConveyorCellCode + com.huikuConveyorCellCode;
                //处理入库任务和回库的任务，按时间排序， 
                var rukuAndhuikuTasklist = allRmsTask.Where(a => rukuAndHuiku.Contains(a.Start_cell)).OrderBy(a => a.create_time).ThenBy(a=>a.Task_no).ThenByDescending(a=>a.status);
                if (rukuAndhuikuTasklist.Any() == true)
                {
                    foreach (var task in rukuAndhuikuTasklist)
                    {
                        //Rmstask 表
                        await DealOneTaskStatus(task, command, cancellationToken);
                    }
                }
                lock (allRmsTask)
                {
                    allRmsTask.RemoveAll(a => rukuAndhuikuTasklist.Contains(a));

                }
                #endregion

                #region 3.处理倒库任务    出库任务 也按照时间  排序  WMS  会按层下发任务
                string chuku = com.chukuConveyorCellCode;
                //处理倒库任务 3是移库  货位到货位的先执行
                var daokuTaskList = allRmsTask.Where(a => chuku.Contains(a.End_Cell) == false).OrderBy(a => a.create_time).ThenBy(a=> a.Task_no).ThenByDescending(a => a.task_kind); 
                if (daokuTaskList.Any() == true)
                {
                    if (needToRemove !=null)
                    {
                        needToRemove.Clear();
                    }
                    
                    foreach (var task in daokuTaskList)
                    {
                        if (task.status != 0)
                        {
                            await DealOneTaskStatus(task, command, cancellationToken);
                            needToRemove.Add(task);
                        }
                        else
                        {
                            //取出当前倒库任务的所有同组货位   判断同组货位里有没有比他任务号小的任务没执行
                           var aheadCell =  com.GetCellFromZXY(task.Start_cell);
                           var strAllSameCell = com.GetAllSameGroupString(aheadCell.group_cell);
                            var moreLittleTask = daokuTaskList.Where(a => a.Task_no < task.Task_no && a.status == 0).ToList();//
                            if (strAllSameCell != null)
                            {
                                 moreLittleTask = daokuTaskList.Where(a => strAllSameCell.Contains(a.Start_cell) && a.Task_no < task.Task_no && a.status == 0).ToList();
                            }
                          
                            if (moreLittleTask?.Any() ==false)
                            {
                                await DealOneTaskStatus(task, command, cancellationToken);
                                needToRemove.Add(task);
                            }
                        }
                    }
                }
                //allRmsTask.RemoveAll(a => daokuTaskList.Contains(a));
                lock(allRmsTask)
                {
                    allRmsTask.RemoveAll(a => needToRemove.Contains(a));
                }
               
                #endregion

                #region 4.出库任务，先找到可用的车，给每个车找一个最近的任务，如果附近没有任务，则不分配    测试过

                //出库逻辑 是先用车找 任务
                //出库任务逻辑    分了2块写的  1.一个加急处理下 已经分车了 但是还没执行的任务    2.是处理没分车的出库任务

                #region  1.同组货位有车  优先选车
                // 找出 RMSTasks 表中所有的 RmsId  取出所有任务  没条件的 
                //var taskRmsIds =(await irmstaskRepository.GetDevicesList()).Select(t => t.Rms_Id).ToList();
                var taskRmsIds =(await irmstaskRepository.GetTaskList()).Select(t => t.Rms_Id).ToList();
                var safeTaskRmsIds = taskRmsIds ?? new List<int>();
                //查出车表中所有的车 list集合
                var _rmsVehiclesRep = await rmsvehiclesRepository.GetRMSVehicleList();

                // 找出所有没任务的车 
                List<Rms_vehicles> rmsList = _rmsVehiclesRep.AsQueryable() .Where(v => !safeTaskRmsIds.Contains(v.rms_id) && v.auto == 1)
                                            .OrderByDescending(v => v.rms_id)
                                            .ToList();


                //找出没分车的 出库任务 ，出库任务类型是2 按任务号小到大遍历
                var chukuTask = allRmsTask.Where(a => a.Rms_Id == 0 && (a.task_kind ==2|| a.task_kind ==3)).OrderBy(a => a.Task_no).ToList();

                //创建个货位集合存储 没选车的任务 起点的货位信息行
                //遍历出库任务 将出库任务起点 加到集合   
                List<WCSCELL> chukuStartCell = new();
                foreach (var ck in chukuTask)
                {
                    var c = com.GetCellFromZXY(ck.Start_cell);
                    #region  剔除移库任务号小的没执行的同通道的出库任务  移库+出库的+移库的+出库这种得考虑
                    
                    //存在当前货位组的移库 任务号小的移库任务没执行的, 当前通道出库不能执行 
                    //var existMoveCell =  allRmsTask.Where(a => a.task_kind == 3 && a.Task_no < ck.Task_no).ToList();
                    //if (existMoveCell?.Any()==true)
                    //{
                    //    foreach (var em in existMoveCell)
                    //    {
                    //        //用当前移库任务的起点  取货货位组   => 取出当前货位组所有货位   移除
                    //        var removeGroupCell = com.GetCellFromZXY(em.Start_cell);
                    //        List<WCSCELL> sameCell = com.GetAllSameGroup(removeGroupCell.group_cell);
                    //        foreach (var sc in sameCell)
                    //        {
                    //            if (sc.cell_code.Contains(ck.Start_cell))
                    //            {
                    //                needToRemove.Add(c);
                    //            }
                    //        }
                    //    }
                    //}
                    #endregion
                    if (c != null)
                    {
                        chukuStartCell.Add(c);
                    }
                }
                //剔除同组外侧没执行的移库的任务起点
                //chukuStartCell.Except(needToRemove);


                List<string> sameGroupHaveRmsAndTask = new();
              
                // 先排除下当前同组货位正在有车干活的，当前通道有车正在干活 这个车不执行  //先找每个车的同组货位，有没有任务，有的话，先执行
                //思路 1.找车的货位组 2.找出同组存在不存在正在干活的车 存在 当前车不去找起点货位
                foreach (var idleRms in rmsList)
                {

                    //取出车当前位置的货位表中的信息
                    var rmsCell =com.GetCellFromZXY(idleRms.current_cell);
                    //找出出库任务起点货位  和  车货位组    是在同一个货位组的
                    var sameGroup = chukuStartCell.Where(a => a.group_cell == rmsCell.group_cell);
                    //跟车有同一个货位组的  出库任务 同组货位的  先找出同组货位有没有其他车正在干活  有移除当前 chukuStartCell 
                    //同组货位优先选车的
                  
                    if (sameGroup?.Any() == true)
                    {
                        string strTempGroupCell = string.Empty;
                        foreach (var ta in sameGroup)
                        {
                            if (strTempGroupCell !=  ta.group_cell)
                            {
                                strTempGroupCell = ta.group_cell;
                                //判断当前货位组是否有正在执行的出库任务 (执行顺序 没执行到去送货的)
                                //取出当前货位组的所有货位
                               var strAllSameCell =  com.GetAllSameGroupString(ta.group_cell);
                                var currentSameGroupHaveRun = chukuTask.Where(a => a.status == 0).ToList();
                                if (strAllSameCell !=null)
                                {
                                    currentSameGroupHaveRun = chukuTask.Where(a => strAllSameCell.Contains(a.Start_cell) && a.status == 0).ToList();
                                }
                              
                                if (currentSameGroupHaveRun?.Any()==true )
                                {
                                    //移除当前货位组的 所有起点任务   查出当前货位组对应的所有货位
                                    // chukuStartCell.Except(com.GetAllSameGroup(ta.group_cell));
                                    sameGroupHaveRmsAndTask.Add(ta.cell_code);

                                }
                            }
                            else
                            {
                                continue;
                            }
                          
                        }
                        string Message = "RMSTask** 出库任务同货位组有车**任务起点：" + sameGroup.First().cell_code + "****车坐标：" + rmsCell.cell_code;
                        _logger.LogInformation(1,Message);
                    }
                }
                //车所在的通道有任务 从任务号小到大执行  移库的先执行完事了
                List<RMSTasks> aheadChukuTaskList = allRmsTask.Where(a => sameGroupHaveRmsAndTask.Contains(a.Start_cell) && (a.task_kind == 2 && a.task_kind ==3)).OrderBy(a => a.Task_no).ToList();
                foreach (var task in aheadChukuTaskList)
                {
                    await DealOneTaskStatus(task, command, cancellationToken);
                }
                lock (allRmsTask)
                {
                    allRmsTask.RemoveAll(a => aheadChukuTaskList.Contains(a));

                }
                   

                #endregion

                #region  2.用车选就近出库选车
                List<string> startNearHaveRms = new();
                //写就近选车    就近选车逻辑是 每次找当前货位组的 任务号最小那个
                //取出所有空闲车
                List<Rms_vehicles> nearbyIdle = _rmsVehiclesRep.AsQueryable().Where(v => !taskRmsIds.Contains(v.rms_id) && v.auto == 1)
                                           .OrderByDescending(v => v.rms_id)
                                           .ToList();
                //取出当前的未执行任务
               var chukuNearbyIdle =  allRmsTask.Where(a => a.Rms_Id == 0 && (a.task_kind == 2|| a.task_kind == 3)).OrderBy(a => a.Task_no).ToList();

                List<WCSCELL> chukuStartCellNearBy = new();
                List<WCSCELL> needToRemoveNearBy = new();
                foreach (var ck in chukuNearbyIdle)
                {
                    var c = com.GetCellFromZXY(ck.Start_cell);
                    #region  剔除移库任务号小的没执行的同通道的出库任务  
                    //存在当前货位组的移库 任务号小的移库任务没执行的, 当前通道出库不能执行 
                    //var existMoveCell = allRmsTask.Where(a => a.task_kind == 3 && a.Task_no < ck.Task_no).ToList();
                    //if (existMoveCell.Any())
                    //{
                    //    foreach (var em in existMoveCell)
                    //    {
                    //        //用当前移库任务的起点  取货货位组   => 取出当前货位组所有货位   移除
                    //        var removeGroupCell = com.GetCellFromZXY(em.Start_cell);
                    //        List<WCSCELL> sameCell = com.GetAllSameGroup(removeGroupCell.group_cell);
                    //        foreach (var sc in sameCell)
                    //        {
                    //            if (sc.cell_code.Contains(ck.Start_cell))
                    //            {
                    //                needToRemoveNearBy.Add(c);
                    //            }
                    //        }
                    //    }

                    //}
                    #endregion
                    if (c != null)
                    {
                        chukuStartCellNearBy.Add(c);
                    }
                }
                //剔除同组外侧没执行的移库的任务起点
              //  chukuStartCellNearBy.Except(needToRemoveNearBy);
                foreach (var idleRms in nearbyIdle)
                {
                    //取出车当前位置的货位表中的信息
                    var rmsCell = com.GetCellFromZXY(idleRms.current_cell);
                  //s  int intCount = 0;
                    string strTempGroupCell = string.Empty;
                    //起点近的车 每次找当前货位组的第一个
                    foreach (var ckStart in chukuStartCellNearBy)
                    {
                        //出库时候一通道一台车这种规则 快
                        if (strTempGroupCell != ckStart.group_cell)
                        {
                            strTempGroupCell = ckStart.group_cell;

                            if (rmsCell.f_z == ckStart.f_z)
                            {
                                int xxx = Convert.ToInt32(rmsCell.f_x - ckStart.f_x);
                                int yyy = Convert.ToInt32(rmsCell.f_y - ckStart.f_y);
                                if (Math.Abs(xxx) <= 6 && Math.Abs(yyy) <= 6)
                                {
                                    //判断当前货位组是否有正在执行的出库任务 (执行顺序 没执行到去送货的)
                                    //取出当前货位组的所有货位
                                    //var strAllSameCell = com.GetAllSameGroupString(ckStart.group_cell);
                                    //var currentSameGroupHaveRun = allRmsTask.Where(a => strAllSameCell.Contains(a.Start_cell)).ToList();// && a.status < 3
                                    //if (currentSameGroupHaveRun?.Any()==true)
                                    //{
                                        startNearHaveRms.Add(ckStart.cell_code);
                                        string Message = "出库任务****起点附近有车****任务起点：" + ckStart.cell_code + "#车坐标：" + rmsCell.cell_code;
                                        _logger.LogInformation(1,Message);
                                        break;
                                  //  }

                                }
                            }

                        }
                        else
                        {
                            continue;
                        }
                        //这要优化成  判断某一层  某一层数量根据车数来  
                        //if (intCount == 3)
                        //{
                        //    break;
                        //}

                    }

                }
                //就近选车执行
                List<RMSTasks> aheadSameGroupChukuTaskList = allRmsTask.Where(a => startNearHaveRms.Contains(a.Start_cell)).ToList();
                foreach (var task in aheadSameGroupChukuTaskList)
                {
                    await DealOneTaskStatus(task, command, cancellationToken);
                }
                lock (allRmsTask)
                {

                    allRmsTask.RemoveAll(a => aheadSameGroupChukuTaskList.Contains(a));

                }
                   


                #endregion

                #endregion

                #region  5.处理剩余的出库和移库任务
                //处理剩余的出库任务，按时间排序，  先安时间升序  然后在按优先级降序（可以调整为 优先级在前  决定权在WMS 如果WMS下的是按顺序的其实就一样了）
                var chukuTaskList = allRmsTask.Where(a => chuku.Contains(a.End_Cell)&& a.task_kind ==3).OrderBy(a => a.create_time).ThenBy(a=>a.Task_no).ThenByDescending(a => a.task_level).ToList();
               
                if (chukuTaskList.Any() == true)
                {
                    foreach (var task in chukuTaskList)
                    {
                        await DealOneTaskStatus(task, command, cancellationToken);
                    }
                }
                lock (allRmsTask)
                {
                    allRmsTask.RemoveAll(a => chukuTaskList.Contains(a));
                }
                    
                #endregion

                #region  6.剩下的任务
                //如果还有其他任务，则处理
                if (allRmsTask.Count > 0)
                {
                    foreach (var task in allRmsTask)
                    {
                        _logger.LogInformation(1,"RmsTaskScheduleCommandHandler****剩下的任务****" + task.Task_no.ToString());
                        await DealOneTaskStatus(task, command, cancellationToken);
                        
                    }
                }
                #endregion

                #region 7.五出库任务的时候  判断入库区域有车没车，没车提前过来等  待补充
                //逻辑是把入库口规划出等待区域，   
                // await TiqianToWaitTask("ruku");
                #endregion

                // await bettey.FindIdlecCharging();

                #region   8.环死锁判断
                //死锁的判断
                //await pLogicAlgorithm.CheckDeathLock();
                #endregion
            }
            catch (Exception ex )
            {
                _logger.LogInformation(1,"RmsTaskScheduleCommandHandler方法异常****:" +ex.Message);
                await commandBus.Notify("AutoFinishRmsTaskCommandHandler", ex.Message);
            }
            finally
            {
                _globalTaskLock.Release();
            }

            #region 无事务方法
            // 不用事务的例子写法     Handler里写的全是逻辑   Repository 里只写数据库逻辑  获取数据用
            ////不用事务的写法
            ////用using 方法  必须得继承 IDisposable 得方法才行
            //var driver = Configuration.Configure("Default");
            //using (var context = driver.CreateContext())
            //{
            //    context.Query<T_SYS_LOG>("select...");
            //    context.Dispose();
            //}

            //context.Close();

            //var schema = database.From<T_SYS_LOG, T_SYS_USER>()
            //.Join(Join.Left, (l, u) => l.LOG_USER == u.USER_ID)
            //.OrderBy((l, u) => l.LOG_TIME, Infrastructure.Database.Order.Descending);
            #endregion
        }

        /// <summary>
        /// 区域车辆限制  特殊区域提前打车逻辑  货位分区域了 连续入库无出库这种 车提前去入库区域等
        /// 1.叫车逻辑，入库区域没车，并且有入库任务(任务数大于2，查WCS的大任务())
        /// 2.没有出库任务  有入库任务
        /// </summary>
        /// <param name="area"></param>
        /// <returns></returns>

        public async Task TiqianToWaitTask(string area)
        {
            #region 逻辑优化部分
            // //取出当前任务列表
            //// var haveOneLayerOutTask = await irmstaskRepository.GetDevicesList();
            // //有出库任务 当前层就不叫车  OneLayerChukuCellCode 配置的常量写出库站台字符串的
            // var haveOneLayerOutTaskCount = haveOneLayerOutTask.AsQueryable().Where(a => com.OneLayerChukuCellCode.Contains(a.End_Cell)).Count();
            // if (haveOneLayerOutTaskCount > 0)
            // {
            //     return;
            // }
            #endregion
            //逻辑是 1.找出没有出库任务的层 2.当前层有入库任务3.当前层入库区域没车
            //取出当前的任务列表
            var TotalRmsTask = await irmstaskRepository.GetDevicesList();
            //按层判断  4 层 
            for (int i = 1; i <= 4; i++)
            {
                #region 注释 逻辑写的比较死
                //循环每层
                //找出没有出库任务的层 OneLayerChukuCellCode 所有的出库站台 01-02-03  z-x-y
                //   var NoOutBoundTaskCount = TotalRmsTask.AsQueryable().Where(a => com.OneLayerChukuCellCode.Contains(a.End_Cell) && Convert.ToInt32(a.End_Cell.Substring(0,2).ToString())==i).Count();
                //如果当前层没有出库任务
                //if (NoOutBoundTaskCount == 0)
                //{
                //    //判断当前层有没有入库任务 且没分车
                //    var isHaveInPutTask = TotalRmsTask.AsQueryable().Where(a => com.rukuConveyorCellCode.Contains(a.Start_cell)&& Convert.ToInt32(a.Start_cell.Substring(0, 2).ToString()) == i && a.Rms_no ==0);
                //    if (isHaveInPutTask.Any())
                //    {
                //        //有入库任务  判断入库区域 有没有车   没车且入库任务也没分车 找空闲车提前过来 当牛马
                //        //判断段入库区域
                //        //给出库区域加到货位集合中
                //        List<WCSCELL> areaLimit = null;
                //        switch (i)
                //        {
                //            case 1:
                //                string[] cellCodes1 = com.rukuAreaCellCode1.Split(';');
                //                foreach (string cellCode in cellCodes1)
                //                {
                //                    WCSCELL cell = new WCSCELL
                //                    {
                //                        cell_code = cellCode
                //                    };
                //                    areaLimit.Add(cell);
                //                }
                //                break;  
                //            case 2:
                //                string[] cellCodes2 = com.rukuAreaCellCode2.Split(';');
                //                foreach (string cellCode in cellCodes2)
                //                {
                //                    WCSCELL cell = new WCSCELL
                //                    {
                //                        cell_code = cellCode
                //                    };
                //                    areaLimit.Add(cell);
                //                }
                //                break;
                //            case 3:
                //                string[] cellCodes3 = com.rukuAreaCellCode3.Split(';');
                //                foreach (string cellCode in cellCodes3)
                //                {
                //                    WCSCELL cell = new WCSCELL
                //                    {
                //                        cell_code = cellCode
                //                    };
                //                    areaLimit.Add(cell);
                //                }
                //                break;
                //            case 4:
                //                string[] cellCodes4 = com.rukuAreaCellCode4.Split(';');
                //                foreach (string cellCode in cellCodes4)
                //                {
                //                    WCSCELL cell = new WCSCELL
                //                    {
                //                        cell_code = cellCode
                //                    };
                //                    areaLimit.Add(cell);
                //                }
                //                break;

                //        }
                //        if (areaLimit != null && areaLimit.Count > 0)
                //        {
                //            //判断起点有没有车
                //            var thisAreaRmsCount =await com.SomeCellsHaveRmsCount(areaLimit);

                //        }

                //    }
                //}
                #endregion
                //发现上面写的逻辑不好 为什么我们不做成入库等待区域 车数 + 即将出库到这的车数 < 一个阈值 这样就叫车  这是不是更好一点
                //同时判断 已经叫车到这的任务数 
                List<WCSCELL> areaLimit = null;
                switch (i)
                {
                    case 1:
                        string[] cellCodes1 = com.rukuAreaCellCode1.Split(';');
                        foreach (string cellCode in cellCodes1)
                        {
                            WCSCELL cell = new WCSCELL
                            {
                                cell_code = cellCode
                            };
                            areaLimit.Add(cell);
                        }
                        break;
                    case 2:
                        string[] cellCodes2 = com.rukuAreaCellCode2.Split(';');
                        foreach (string cellCode in cellCodes2)
                        {
                            WCSCELL cell = new WCSCELL
                            {
                                cell_code = cellCode
                            };
                            areaLimit.Add(cell);
                        }
                        break;
                    case 3:
                        string[] cellCodes3 = com.rukuAreaCellCode3.Split(';');
                        foreach (string cellCode in cellCodes3)
                        {
                            WCSCELL cell = new WCSCELL
                            {
                                cell_code = cellCode
                            };
                            areaLimit.Add(cell);
                        }
                        break;
                    case 4:
                        string[] cellCodes4 = com.rukuAreaCellCode4.Split(';');
                        foreach (string cellCode in cellCodes4)
                        {
                            WCSCELL cell = new WCSCELL
                            {
                                cell_code = cellCode
                            };
                            areaLimit.Add(cell);
                        }
                        break;

                }
                if (areaLimit != null && areaLimit.Count > 0)
                {
                    //判断起点附近有没有车
                    var thisAreaRmsCount = await com.SomeCellsHaveRmsCount(areaLimit,serviceProvider);
                    //取出入库区域 对应的货位号
                    var sameAreaCellCode = areaLimit.Select(a => a.cell_code).Distinct();
                    //取出的是有没有到入库区域为终点的任务  --并且没分车的 && a.Rms_Id != 0  这个就包含了去当前等待位置等待车的任务
                    var willHaveRmsCount = TotalRmsTask.AsQueryable().Where(a => sameAreaCellCode.Contains(a.End_Cell)).Count();
                    //阈值设置的2
                    if (thisAreaRmsCount + willHaveRmsCount < 2)
                    {

                    }
                }
            }
        }

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _taskSemaphores = new();
        /// <summary>
        /// 处理四向车的大任务，对应任务状态不同的状态标识，处理对应的逻辑
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> DealOneTaskStatus(RMSTasks task, RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {
            var taskNoLocked = task.Task_no.ToString();
            var sem = _taskSemaphores.GetOrAdd(taskNoLocked, _ => new SemaphoreSlim(1, 1));
            bool lockAcquired = false;
            // 对单个任务的处理加锁（可选，根据实际并发强度调整）
            //await _globalTaskLock1.WaitAsync();
            lockAcquired = await sem.WaitAsync(0, cancellationToken);
            if (!lockAcquired)
            {
                _logger.LogInformation(1, $"任务号{taskNoLocked}正在处理中，丢弃本次当前任正在去起点或者终点，杜绝重复执行");
                return false;
            }

            //_logger.LogInformation(1, "DealOneTaskStatus****方法任务****" + task.Task_no.ToString()+"status:"+ task.status.ToString());
            _logger.LogInformation(1, "执行DealOneTaskStatus方法处理任务开始，任务编号：{TaskNo}，当前状态：{TaskStatus}", task.Task_no, task.status);


            //用任务状态进行步进判断
            //任务状态  任务没执行一步 对应的status 都会更新为新的状态
            switch (task.status)
            {
                //case 0:
                //    // 任务初始化,选择车辆  测试完成了
                //    await DealTaskWithStatus_SelectRms(task, command, cancellationToken);
                //    break;
                case 1:
                    // 小车导航去起点  
                    await DealTaskWithStatus_ToStart(task, command, cancellationToken);
                    break;
                //case 2:
                //    //取货
                //    await DealTaskWithStatus_UpToGetGoods(task, command, cancellationToken);
                //    break;
                case 3:
                    // 小车导航去终点  送货
                    await DealTaskWithStatus_ToEnd(task, command, cancellationToken);
                    break;
                //case 4:
                //    // 小车放货
                //    await DealTaskWithStatus_DownToPutGoods(task, command, cancellationToken);
                //    break;
                case 5:
                //// 发送指令的
                //await DealTaskWithStatus_DownToPutGoods(task, command);
                //break;
                #region 换层相关
                //case 31:
                //case 32:
                //case 33:
                //case 34:
                //case 35:
                //    if (task.Status > 30 && task.Status < 40)
                //    {
                //        var rcl = App.GetRequiredService<RmsChangeLayer>();
                //        await rcl.GenerateElevatorInstr(task);
                //    }

                //    break;
                #endregion

                case 600:
                    // 未送货的任务，取消该车辆，再分车
                    await DealTaskWithStatus_ChangeRms(task, command, cancellationToken);
                    break;
                case 900:
                    // 任务取消
                    await DealTaskWithStatus_Cancel(task, command, cancellationToken);
                    break;
                //case 999:
                //    // 任务完成
                //    await DealTaskWithStatus_Finish(task, command, cancellationToken);
                //    break;
                default:
                    break;
            }

            _logger.LogInformation(1, "执行DealOneTaskStatus方法处理任务结束，任务编号：{TaskNo}，当前状态：{TaskStatus}", task.Task_no, task.status);

            //_globalTaskLock1.Release();
            //安全释放锁
            if (lockAcquired)
            {
                sem.Release();
                if (sem.CurrentCount == 1)
                {
                    _taskSemaphores.TryRemove(taskNoLocked, out _);

                }

            }

            return true;

        }

        private static readonly SemaphoreSlim _globalSelectRms = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 处理初始化生成的任务  选车  okk  Kevin  没用的家伙
        /// 选车就是一个车一个任务 不会多车
        /// 
        /// 选车都是满载 按照满载算法
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        private async Task DealTaskWithStatus_SelectRms(RMSTasks task, RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {

            // 1.增加 有每层固定出库口任务执行   这种入库任务不进行选车 ??????
            //提示有出库任务正在执行，出库任务就近选车，等待位置和终点位置车去携带  入库任务，在终点送货完成时候触发
            //增加这想法逻辑   没有出库任务就正常选车
            //await _globalSelectRms.WaitAsync(cancellationToken);


            #region  增加个校验 当前任务已经分车了  不让在进了
            var currentVechicleFind = await irmstaskRepository.CheckVehical(task.Task_no);
            if (currentVechicleFind?.Any() == false)
            {
                return;
            }
            #endregion 




            //代码块的执行时间
            //System.Diagnostics.Stopwatch palletizeDemoliteFullTime = new();
            //palletizeDemoliteFullTime.Start();

            //取出配置表中的所有数据
            var common = com._dictDataRep;
            //选中的四向车
            Rms_vehicles selectRms = null;
            //临时变量 比较路径最小的真是距离  存到当前变量
            long smalllength = long.MaxValue;
            //节点定义的实例化
            List<Node> minRouteNode = new List<Node>();
            // 复制新的集合查询 车的信息表 IEnumerable<Rms_vehicles> 
            //  var _rmsvehicles = await rmsvehiclesRepository.GetRMS();
            //查询出所有无任务的四向车
            // select v.rms_name from rms_vehicles v left join rms_tasks t on v.rms_id = t.Rms_Id where v.task_no =0
            //车表的集合
            var _rmsVehiclesRep = await rmsvehiclesRepository.GetRMS();
            //RMS任务表的集合
            var _rmsTask = await irmstaskRepository.GetDevices();
            var rmsTaskID = _rmsTask.Select(a => a.Rms_Id);

            //找出所有无任务的车  
            //并且set赋值
            List<Rms_vehicles> rmsList = _rmsVehiclesRep.Where(a => !rmsTaskID.Contains(a.rms_id) && a.auto == 1 && a.hand_status == 1).OrderByDescending(a => a.rms_id).ToList();
            //List<Rms_vehicles> rmsListtest = _rmsVehiclesRep.Where(a=> !rmsTaskID.Any(x=>x==a.rms_id) && a.auto ==1&&a.hand_status ==1).OrderByDescending(a=>a.rms_id).ToList();

            #region 注释
            //List<Rms_vehicles> rmsList1 = _rmsVehiclesRep.GroupJoin(_rmsTask, v => v.rms_id, t => t.Rms_Id,(v, tGroup) => new { Vehicle = v, Tasks = tGroup })
            //                            .SelectMany(x => x.Tasks.DefaultIfEmpty(),
            //                            (x, t) => new { Vehicle = x.Vehicle, Task = t })
            //                            .Where(x => x.Task?.Task_no == 0 && x.Vehicle.auto == 1)
            //                            .OrderByDescending(x => x.Vehicle.rms_id)
            //                            .Select(x => new Rms_vehicles
            //                            {
            //                                rms_id = x.Vehicle.rms_id,
            //                                rms_name = x.Vehicle.rms_name,
            //                                current_cell = x.Vehicle.current_cell,
            //                                rms_status = x.Vehicle.rms_status,
            //                                rms_ip = x.Vehicle.rms_ip,
            //                                auto = x.Vehicle.auto,
            //                                current_layer = x.Vehicle.current_layer,
            //                                connected = x.Vehicle.connected,
            //                                battey = x.Vehicle.battey,
            //                                batteing = x.Vehicle.batteing
            //                            })
            //                            .ToList();
            //Z-X-Y 开始层   货位表中是按 层列排来的
            //这代码通用优化下  在RMS_Task 表中加了起始层和 终止层   这改成去那两个字段 ？？？？


            //  int startLayer = Convert.ToInt32(task.Start_cell.Substring(0,2));
            //  int endLayer = Convert.ToInt32(task.End_Cell.Substring(0, 2));

            #endregion

            //任务的起始层
            int startLayer = task.Start_Z;
            //人物的结束层
            int endLayer = task.End_Z;

            //空闲车的选车逻辑
            if (rmsList.Count > 0)
            {

                #region 1.找出跟任务同层的可用空闲的全部车辆（包括电池电量正常的，自动的，无报警的） ，找出所有在线且同层的车  报警和状态不正常的不能选
                // 1. 先选出所有可用空闲的空车
                List<Rms_vehicles> allUseFullVehicle = new();

                //对车进行个条件筛选   排除 状态不正常的   排除不同层的 排除电量低的 排除正在充电的

                //取出可用的车
                foreach (var rms in rmsList)
                {
                    //  Z-X-Y   Z-层  X-排  Y-列 01-02-03  层
                    int vehicleLayer1 = Convert.ToInt32(rms.current_cell.Substring(0, 2));
                    //1.取出当前车的层   只判断同层的车
                    int vehicleLayer = Convert.ToInt32(rms.current_layer);
                    if (vehicleLayer != startLayer)
                    {
                        continue;
                    }


                    //1.四向车PLC自动状态检测  2.软件允许接收任务    3.PLC车辆连接状态（预留补充在PLC连接不上的时候修改数据库状态）
                    var re2 = await com.CheckRmsAutoUseful(rms.rms_name, serviceProvider);
                    if (re2 == false)
                    {
                        continue;
                    }


                    //排除电量低的 低于40的 和正在充电 电量低于百分之5的
                    var re = com.CheckBatteyUsefulStatus(rms, out string err);
                    if (re == 0)
                    {
                        continue;
                    }

                    //排除车报警的 FaultState
                    var devinfo = cGetInfo.GetDeviceInfo(rms.rms_id);
                    if (devinfo.FaultState == 0)
                    {
                        continue;
                    }
                    //低电量报警的也要排除
                    if (devinfo.LowBattery == 1)
                    {
                        continue;
                    }
                    allUseFullVehicle.Add(rms);
                }

                #endregion

                #region   2.当前层没车 等待！
                //本层没有车的  对应任务标记信息   
                //本层没有可用车   这只做提示 不做触发换层，等其他层任务都完事  自动换层部分代码 进行换层逻辑设计

                if (allUseFullVehicle.Count == 0)
                {
                    //task.remark = "本层没有可用的车，请等待";
                    //await irmstaskRepository.UpdateAsyncRemark(task);
                    return;
                }

                #endregion

                #region 如果未分车的任务数大于车数，则考虑限制流量（限制入库的）

                // var waitRmsTaskCount =  (await irmstaskRepository.GetDevices()).AsQueryable().Where(a => a.Rms_Id != 0).Count();
                //获取所有的设备信息
                //var tempWaitRmsTaskCount =  await irmstaskRepository.GetDevices();
                ////获取RMS任务当前行的数量
                //var waitRmsTaskCount =  tempWaitRmsTaskCount.AsQueryable().Where(a=>a.Rms_Id !=0).Count();

                //找出已经分车的任务数 
                var waitRmsTaskCount = (await irmstaskRepository.GetAllNotBusyTasK()).Count();

                if (waitRmsTaskCount > allUseFullVehicle.Count)
                {
                    #region 入库任务数量限制   出库任务数过多时候 不主动调用车过来干入库，都让出库强行关联逻辑触发

                    //延迟加载写法  实际只需要加载一次  没给做到后台线程里面
                    if (string.IsNullOrEmpty(com.rukuConveyorCellCode))
                    {
                        await com.InitConnectRmsServer(serviceProvider);
                    }
                    else
                    {
                        if (com.rukuConveyorCellCode.Contains(task.Start_cell))
                        {
                            //Rms_Id 是车号   就是已经分车了的 并且是当前起点的
                            //  var alreadHaveRmsRukuTaskCount = (await irmstaskRepository.GetDevices()).AsQueryable().Where(a => a.Rms_Id != 0 && com.rukuConveyorCellCode.Contains(a.Start_cell)).Count();
                            var alreadHaveRmsRukuTaskCount = (await irmstaskRepository.GetAllBusyTasK(startLayer)).AsQueryable().Where(a => com.rukuConveyorCellCode.Contains(a.Start_cell)).Count();

                            var rukuRmsCountSetting = com.GetDictValue("每层入库最大车辆数");
                            int maxCount = int.TryParse(rukuRmsCountSetting, out var count) && count > 0 ? count : 2;
                            if (alreadHaveRmsRukuTaskCount >= maxCount)
                            {
                                var remarkUpdate = "任务繁忙-入库任务的车辆已有:" + rukuRmsCountSetting + "个";
                                if (!string.Equals(task.remark, remarkUpdate))
                                {
                                    task.remark = remarkUpdate;
                                    //封装的修改方法
                                    await irmstaskRepository.UpdateAsyncRemark(task);
                                }

                                return;
                            }

                        }
                    }

                    #endregion

                    //回库任务的限制（不限制）

                    //出库任务的限制（不限制）
                }
                #endregion

                #region 同组货位，执行顺序的判断   做个顺序判断
                //Keep silent   Please refrain from expressing yourself
                var checkRe = await com.CheckCurRmsTaskABBARmsTask(task, serviceProvider);
                if (string.IsNullOrEmpty(checkRe) == false)
                {
                    if (!string.Equals(task.remark, checkRe))
                    {
                        task.remark = checkRe;
                        await irmstaskRepository.UpdateAsyncRemark(task);
                    }
                    return;
                }
                #endregion

                #region  1.判断起点和终点可行，才能选车    出库任务判断
                if (task.Start_Device == 1801 || task.Start_Device == 1802 || task.Start_Device == 1803 || task.Start_Device == 1803)
                {
                    if (startLayer == endLayer)
                    {
                        #region 调用A*算法
                        //利用起点货位 编码  kkk 找出当前行货位所有信息
                        var startCell = com.GetCellFromZXY(task.Start_cell);
                        //利用终点货位 编码 kkkk 找出当前货位的所有信息
                        var endCell = com.GetCellFromZXY(task.End_Cell);

                        #region  业务逻辑  解析车起点终点状态    
                        if (startCell == null)
                        {
                            task.remark = "起点坐标无法解析，无法选车。" + task.Start_cell;
                            if (task.Error_SplitStatus < com.RmsTaskSplitError)
                            {
                                //任务异常  无法拆分 
                                task.Error_SplitStatus = com.RmsTaskSplitError;
                                task.status = com.RmsTaskSplitError;
                            }
                            await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
                            return;
                        }
                        if (endCell == null)
                        {
                            task.remark = "终点坐标无法解析，无法选车。" + task.End_Cell;
                            if (task.Error_SplitStatus < com.RmsTaskSplitError)
                            {
                                //任务异常
                                task.Error_SplitStatus = com.RmsTaskSplitError;
                                task.status = com.RmsTaskSplitError;
                            }
                            await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
                            return;
                        }

                        #endregion

                        //var allNode = _cellRep.CopyNew().AsQueryable().Where(a => a.FZ == startLayer).ToList();
                        //取出当前层的所有节点
                        var allNode = await cellCommonRepository.GetAllCurCell(startLayer);

                        //空车或者满载  这要判断满载 路径能搞通不
                        //出库肯定是满载
                        var emptyCar = false;



                        //1.调用当前方法制作点  向地图中增加可选取的点位  创建地图
                        List<WCSCELL> noRmsCell = null;
                        await astart.MakeMappNodeState(allNode, task.Start_cell, task.End_Cell, emptyCar, noRmsCell, false, false);
                        //在制作好地图节点后，调用此方法，制作地图节点的边方向
                        await astart.MakeMappNodeEdge(allNode, task.Start_cell, task.End_Cell, emptyCar);
                        //根据已经设置好的地图ms，生成AStarNode
                        astart.GeneralNodeListAndEdge();
                        //选车空车逻辑 最宽松的算法逻辑  有最短路就走  true  是空车 逻辑
                        Dictionary<string, int> locker = null;
                        var routeKeyNodes = astart.GetUsefulRouteNode(task.Start_cell, task.End_Cell, true, locker, out int allCount);
                        #endregion



                        //调用算法前 
                        //阻挡的情况优先级到201   中途有货 选不出路径
                        if (routeKeyNodes == null || routeKeyNodes.Count == 0)
                        {
                            var UpdateRemark = "无法从起点" + task.Start_cell + "到终点" + task.End_Cell + "，起点和终点外侧是否有货阻挡,请等待";

                            if (!string.Equals(UpdateRemark, task.remark))
                            {
                                task.remark = UpdateRemark;
                                if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                {
                                    //任务异常
                                    task.Error_SplitStatus = com.RmsTaskSplitError;
                                    //task.status = com.RmsTaskSplitError;
                                    //await irmstaskRepository.UpdateRemarkAndErrorSplit(task);

                                }
                                await irmstaskRepository.UpdateErrorAndReamrk(task);
                            }
                            return;
                        }

                    }
                }
                #endregion

                #region  分车限制 按层做限制 和判断起点和终点   这个根据现场需要   每一层单独的出库逻辑

                #endregion

                #region  2.(没有提前选车)计算起点货位和所有四向车的距离，排序，从小到大，找到可以生成路径的四向车
                //选车部分逻辑  正式开始选车
                //判断车是否被选种
                if (selectRms == null)
                {
                    //此处的车都是可用的
                    //上面取出来的所有可用的车
                    if (allUseFullVehicle.Count != 0)
                    {
                        //遍历所有可用的车  单词写的不对 凑合用！
                        foreach (var rms in allUseFullVehicle)
                        {
                            #region 调用A*算法,先生成一个地图，包括所有货位和道路  先把当前层的地图搞出来  延迟加载着
                            // AStar astart = App.GetRequiredService<AStar>();
                            //这里从货位表中获取节点属性，必须过滤层，只获取当前层的节点   
                            // var allNode = (await cellCommonRepository.GetCell()).AsQueryable().Where(a => a.f_z == startLayer).ToList();
                            //
                            var allNode = await cellCommonRepository.GetAllCurCell(startLayer);
                            #endregion

                            #region  如果车坐标和起点坐标相同 则直接选车  
                            if (rms.current_cell == task.Start_cell)
                            {
                                smalllength = 0;
                                selectRms = rms;
                                break;
                            }
                            #endregion

                            //每次的逻辑是 1.先看起点到终点的地图路径通不通  2.在算哪太车到起点的距离最短 来选车

                            //记录下 每台车去起点的拐点数 和节点总数
                            //空载是true   满载是false
                            var emptyCar = true;
                            //参数  allNode 是当前层的所有的点  current_cell当前车的当前位置  Start_cell 是当前任务的起点设备  emptyCar  true空载
                            //制作地图 把当前符合地图点的节点加到地图里
                            //三部曲 1.先增加 地图中 天选之 节点 和 对应的节点对应的 cell_type 类型
                            List<WCSCELL> noRmsCell = null;
                            await astart.MakeMappNodeState(allNode, rms.current_cell, task.Start_cell, emptyCar, noRmsCell, false, false);

                            //进一步过滤节点 留下有用的带方向和属性的点
                            //2. 将第一部曲对应的点 增加方向存储   GroupDirection 方向字段  方向是MapEdgeDirect 这个枚举里存储的
                            await astart.MakeMappNodeEdge(allNode, rms.current_cell, task.Start_cell, emptyCar);

                            //根据已经设置好的地图ms，生成AStarNode  生成邻节点
                            //3. 根据前2部曲， 判断出对应方向的邻节点  每一个节点找邻节点   别且将当前数据返回为 AStarNode 的数据类型结构
                            astart.GeneralNodeListAndEdge();

                            //所有的拐点   返回的是可走路径线段的端点  
                            Dictionary<string, int> locker = null;
                            var routeKeyNodes = astart.GetUsefulRouteNode(rms.current_cell, task.Start_cell, true, locker, out int allCount);

                            //没取出当前车的点  就是当前车无法到达  回溯节点是0 也就是车不行
                            if (routeKeyNodes == null || allCount <= 0)
                            {
                                continue;
                            }

                            //权重瞎乱写的 kkkk  
                            //所有回溯节点数量  + 返回直线段拐点 * 4系数
                            var routeRealDistance = allCount + routeKeyNodes.Count * 3;     //路径真实距离=所有节点数+拐点数*权重，权重=4


                            #region 充电中，则降低先选的优先级（认为最远）(待优化)  特殊想法  选车时候增加充电的车也可以选取
                            //思路是充电中的车也可以被选取去工作  但是加大他的选车权重   他的选车权重最大
                            if (rms.batteing == 1)
                            {
                                routeRealDistance += 20;
                            }
                            #endregion
                            //循环选取最近距离的车
                            if (routeRealDistance < smalllength)
                            {
                                smalllength = routeRealDistance;
                                minRouteNode = routeKeyNodes;
                                selectRms = rms;
                            }
                        }
                    }

                }
                #endregion

                #region 回库的任务，如果有出库任务的指令，则暂时不选车，除非超时   当前层有出库任务  OK
                //设计思路 1.当前层的入库任务不进行 非终点等待区域外车辆的选车
                //2.会在出库任务完成的时候做关联选车逻辑   硬关联
                //出库任务有2个以上的


                //先判断当前任是入库任务 切当前层有出库任务
                if (task.task_kind == 1)
                {
                    //获取出当前层的所有出库任务
                    var outTaskCount = await irmstaskRepository.SelectTaskCountByLayer(endLayer);
                    //如果存在出库任务  不存在出库任务 不进行  限制  存在出库任务进行限制选车
                    //if (task.create_time != null)
                    //{
                    //    DateTime currentTime = DateTime.Now;
                    //    TimeSpan diff = (TimeSpan)(currentTime - task.create_time);
                    //    //判断当前任务的时间超时没超时  没超时
                    //    var chaoshiConfig = com.chaoshiConfig;
                    //    //任务数大于2  并且没有超时的任务
                    //    if (outTaskCount.Count() > 2 && diff.TotalMinutes < double.Parse(chaoshiConfig))
                    //    {
                    //        var remarkUp = "有当前层出库任务数大于2，且等待时间不超过" + chaoshiConfig + "分钟，暂时不分车";
                    //        if (!task.remark.Equals(remarkUp))
                    //        {
                    //            task.remark = remarkUp;
                    //            await irmstaskRepository.UpdateAsyncRemark(task);
                    //        }

                    //        return;
                    //    }
                    //}

                }


                #endregion

                #region 如果起点货位组有车，且选到的车不是这台车，则不分车  逻辑判断  (判断货位组是几台车)

                if (selectRms == null)
                {
                    return;
                }




                if (selectRms != null)
                {
                    //如果是货位，将同组货位都考虑，否则，只考虑要检查的位置
                    //取出车表
                    var allRmsVehical = await rmsvehiclesRepository.GetRMSVehicleList();
                    //返回起点货位的行
                    var startcell = await cellCommonRepository.GetCellFromZXY(task.Start_cell);

                    string checkCellCode = startcell.cell_code;

                    if (startcell.cell_type == 1)
                    {
                        //返回同组货位组的所有货位
                        var sameGroupCells = com.allCell.Where(a => a.group_cell == startcell.group_cell && a.cell_code != startcell.cell_code).Select(a => a.cell_code).Distinct();

                        foreach (var c in sameGroupCells)
                        {
                            checkCellCode += ";" + c;
                        }
                    }



                    //当前货位组中除了选中车的其他所有车
                    var _startCellHaveOtherRms = allRmsVehical.Where(a => checkCellCode.Contains(a.current_cell) && a.rms_id != selectRms.rms_id).ToList();

                    if (_startCellHaveOtherRms != null && _startCellHaveOtherRms.Count() > 0)
                    {
                        foreach (var startCellHaveOtherRms in _startCellHaveOtherRms)
                        {
                            var updateRemark = "起点货位组有无法被选择的车辆，车号：" + startCellHaveOtherRms.rms_name + ",等待该车辆避让或离开。" + "检查的位置：" + checkCellCode;
                            if (!string.Equals(task.remark, updateRemark))
                            {
                                task.remark = updateRemark;
                                await irmstaskRepository.UpdateAsyncRemark(task);
                            }


                            #region 如果这台车任务无法执行，则取消这台车的任务  1.当前货位组有车  


                            try
                            {
                                //取出当前车号对应的RMSTask    其它车的任务   这个车如果是导航去终点的 并且没生成 小任务  给当前任务更新成600取消当前车重新分车
                                //需要理解的是咱们拆小任务时候是看当前车能执行不能执行的  有可能选车时候能执行  车去取货 到取货点这段时间车有问题了  那这个车
                                //对应的任务就需要替换

                                var startCellRmsTasks = await irmstaskRepository.GetRmsTask(startCellHaveOtherRms);
                                if (startCellRmsTasks.Count > 0)
                                {
                                    //3是小车导航去终点     导航去终点的任务   
                                    //status 2 是小车导航去终点  小车没取货的 
                                    //处理异常时候 需要卸货   判断当前车的状态
                                    //异常的任务  任务状态异常 
                                    //1.先处理 小车没取货的
                                    //2.增加个等于3的  等于3的情况  当前车需要发送当前位置的放货 并且把库存更新回去
                                    if (startCellRmsTasks[0].status <= 3 && (startCellRmsTasks[0].Error_SplitStatus > 200 && startCellRmsTasks[0].Error_SplitStatus < 210))
                                    {

                                        var startCellRmsInstrsCount = (await rmsInstructionsRepository.GetRMSInstructionsByVehicalNo(startCellHaveOtherRms.rms_id)).Count();

                                        //小任务数为0   小任务因为异常被删除了
                                        if (startCellRmsInstrsCount == 0)
                                        {
                                            var returnResult = irmstaskRepository.updateRmsStatus(startCellRmsTasks[0], 600, 0);
                                            string Message = "无法选车,更新600处理，起点货位有车" + startCellHaveOtherRms.rms_name + "，且该车辆的任务无法执行" + startCellRmsTasks[0].pallet_barcode;
                                            _logger.LogInformation(1, "常规日志：变更车辆" + Message.ToString());
                                            return;
                                        }
                                    }
                                    ;



                                }
                                return;
                            }
                            catch (Exception ex)
                            {
                                //返回当前线程正在执行的方法
                                string TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
                                string Message = ex.Message + ex.StackTrace;
                                _logger.LogInformation(2, "异常日志RmsTaskScHandler:" + Message.ToString() + "");
                            }
                            #endregion

                            return;
                        }

                    }
                }

                #endregion

                #region 更新选中车辆
                //选到车了
                if (selectRms != null)
                {

                    var selRe = await pLogicAlgorithm.TaskAlreadSelectRmsUpdateInfoAsync(task, selectRms);
                    //选车方法块运行方法的时间
                    //  palletizeDemoliteFullTime.Stop();
                    if (selRe == true)
                    {
                        //判断选中的车是不是在充电 是在充电  取消充电  切点 事件
                        //正常任务  判断当前车再没在充电的情况
                        if (selectRms.batteing == 1)
                        {

                            //满电结束充电标识  有这个标识 触发充电结束事件
                            RmsTaskScheduleEvent ChargeEndEvent = new RmsTaskScheduleEvent();
                            ChargeEndEvent.EventName = "ChargeEndS";
                            ChargeEndEvent.Vehicale = selectRms;
                            ChargeEndEvent.CurrentCell = selectRms.current_cell;
                            await commandBus.Trigger(ChargeEndEvent, cancellationToken);

                        }


                        // string RequestParam = "****"+palletizeDemoliteFullTime.ElapsedMilliseconds.ToString() + "毫秒#";
                        _logger.LogInformation(1, "RMSSelectTask****" + "****" + task.pallet_barcode + "起点：" + task.Start_cell + "-终点：" + task.End_Cell + "。选车：" + selectRms.rms_name + "#" + selectRms.current_cell);
                    }
                    else
                    {
                        var upRemark = "未选到合适的四向车，请等待。";
                        if (!string.Equals(task.remark, upRemark))
                        {
                            task.remark = upRemark;
                            _ = await irmstaskRepository.UpdateAsyncRemark(task);
                        }

                    }
                }
                else
                {
                    //等待空闲车
                }
                #endregion

            }
            else
            {
                var updateRemark = "没有空闲的四向车，任务暂不执行";

                if (!string.Equals(task.remark, updateRemark))//!task.remark.Equals(updateRemark)
                {
                    task.remark = updateRemark;
                    _ = await irmstaskRepository.UpdateAsyncRemark(task);
                }
            }
            //_globalSelectRms.Release();
        }

        private static readonly SemaphoreSlim _globalToStart = new SemaphoreSlim(1, 1);
        /// <summary>

        /// <summary>
        /// 从四向车当前位置，导航去起点  2.选车完成状态是1和2  小车导航去起点 
        /// 1.要通过车表取出车的当前位置 Kevin
        /// Update KUn 2.0 
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_ToStart(RMSTasks task, RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {
            await _globalSelectRms.WaitAsync(cancellationToken);
            _logger.LogInformation(1, "执行DealTaskWithStatus_ToStart去起点方法开始，任务编号：{TaskNo}，当前状态：{TaskStatus}", task.Task_no, task.status);
            try
            {

     


                #region  1.1 校验当前步骤是不是相等 控制多线程 ook
                var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
                if (curRmstask ==null ||curRmstask.status != 1)
                {
                    return;
                }
                #endregion

                #region 新增时间控制 Update KUn 4.0 
                //if (task.LastRmsHandleTime is { } && (DateTime.Now - DateTime.Parse(task.LastRmsHandleTime)).TotalMilliseconds < 3000)
                //{
                //    return;
                //}
                //task.LastRmsHandleTime = DateTime.Now.ToString();
                //await irmstaskRepository.updateRmsLastRmsHandleTime(task);
                #endregion
                #region     oook1.校验四向车是否有避让任务，有避让任务先不生成去起点的指令，   (如果要判断避让任务等，必须加上相同车号的条件，条码和车号相等的是避让任务)  多个避让和充电的一个个来
                //1.先判断当前车有么有避让任务
                //避让任务条码等于车号 TaskKind 大于90  判断当前任务对应的车有没有避让任务  有避让任务就先执行避让任务 
                // var _rmsTaskRep =await irmstaskRepository.GetDevices();
                //取出当前任务中 任务类型是避让任务的 是当前车对应的  （当前车可能有多条任务  避让任务和当前要执行的任务 ） 为了有避让任务先执行避让任务
                // var rmsBrTask = _rmsTaskRep.AsQueryable().Where(a => (a.pallet_barcode == task.Rms_no.ToString() || (a.task_kind > 90 && a.Rms_no == task.Rms_no)) && a.Task_no != task.Task_no).Count();
                //排除自己的所有避让任务

                #region     校验 防御性编程   ook
                if (task ==null)
                {
                    return;
                }
                #endregion


                #region  校验避让任务 
                var _rmsTaskRep = await irmstaskRepository.GetAvoidtask(task);
                var rmsBrTask = _rmsTaskRep.Count();
                if (rmsBrTask > 0)
                {
                    //var a = _rmsTaskRep.First().Task_no;
                    if (task.task_kind < 90)
                    {
                        var updateReamrk = task.Rms_no + "有避让任务，要先执行避让任务";
                        if (!string.Equals(task.remark, updateReamrk))
                        {

                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                            {
                                clueLog = $"任务号{task.Task_no}{updateReamrk}",
                                clue = updateReamrk,
                                task = task
                            });
                            //task.remark = updateReamrk;
                            //await irmstaskRepository.UpdateAsyncRemark(task);
                        }
                        return;
                    }
                    else
                    {
                        //有多条避让任务  要先执行小的 小的执行完了才能执行
                        //判断当前任务号是不是当前车里最小的那个 不是不能执行

                        //var allTasks = _rmsTaskRep.OrderByDescending(t => t.Task_no).FirstOrDefault();
                        //Update KUn 2.0   找出最大的避让任务先走
                        var allTasks = _rmsTaskRep.Aggregate((max, cur) => cur.Task_no > max.Task_no ? cur : max);
                        allTasks = _rmsTaskRep.Any() ? allTasks : null;

                        #region 注释
                        //var maxTaskNo = _rmsTaskRep.Max(t => t.Task_no);
                        //var maxTaskNo = _rmsTaskRep.Max(t => (int?)t.Task_no);
                        //if (maxTaskNo.HasValue && task != null)
                        //{
                        //    if (maxTaskNo.Value > task.Task_no)
                        //    {
                        //        return;
                        //    }
                        //}
                        #endregion

                        //if (allTasks != null && task != null)
                        //{
                        //    // 比较当前任务的Task_no是否小于最大的Task_no
                        //    if (allTasks.Task_no > task.Task_no)
                        //    {
                        //        return;
                        //    }
                        //}
                        //Update KUn 2.0
                        if (allTasks is not null && task is not null && allTasks.Task_no > task.Task_no) { return; }
                    }
                }
                #endregion

                #endregion

                #region  注释
                //当前位置与任务起点不相同，判断是否有运动指令，没有则生成
                // var _rmsInstructionsRep = await rmsInstructionsRepository.GetRMSInstructions();
                //因为四向车任务都是一条条拆分的  所以判断四向车小任务列表中有没有当前WCS对应的任务号
                //var instrCount = _rmsInstructionsRep.AsQueryable().Where(a => a.task_no == task.Task_no).Count();
                #endregion

                #region    去起点进入算法算路

                //通过大任务号去出对应的小任务数量
                //var _rmsInstructionsRep = await rmsInstructionsRepository.GetRMSInstructionsByTaskNo(task.Task_no);
                //var instrCount = _rmsInstructionsRep.Count();
                //Update KUn  2.0 获取当前任务得小任务数
                var instrCount = await rmsInstructionsRepository.GetRMSInstructionsCountByTaskNo(task.Task_no);
                if (instrCount == 0)
                {
                    //从车表中取出当前车的所有信息
                    // 获取四向车当前位置
                    //判断当前任务选的车取出当前任务的车表   后面要用当前车位置等一些信息
                    // var _rmsVehiclesRep = await  rmsvehiclesRepository.GetRMS();
                    //   Rms_vehicles rmsVehicles = _rmsVehiclesRep.AsQueryable().Where(a => a.rms_id == task.Rms_Id).First();

                    //获取当前车 的全部信息
                    Rms_vehicles rmsVehicles = await rmsvehiclesRepository.GetRmsVehicle(task.Rms_Id);

                    //车号查出车表是空的 标记当前任务异常
                    if (rmsVehicles == null)
                    {
                        #region   防止数据库配置信息被删除了 Update KUn 2.0
                        var Updateremark = "任务丢失四向车信息，请手动配置";

                        if (!string.Equals(Updateremark, task.remark))
                        {
                            #region  老咕噜棒子
                            //201是拆分不了的任务
                            //task.remark = Updateremark;
                            //if (task.Error_SplitStatus < com.RmsTaskSplitError)
                            //{
                            //    //任务异常
                            //    task.Error_SplitStatus = com.RmsTaskSplitError;

                            //}
                            //await irmstaskRepository.UpdateErrorAndReamrk(task);
                            #endregion


                            var ErrorStatus = 0;
                            if (task.Error_SplitStatus < com.RmsTaskSplitError)
                            {
                                ErrorStatus = com.RmsTaskSplitError;
                            }
                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                            {
                                clueLog = $"任务号{task.Task_no}{Updateremark}",
                                clue = Updateremark,
                                ErrorSplitStatus = ErrorStatus,
                                task = task
                            });
                        }
                        return;
                        #endregion
                    }
                    else
                    {
                        try
                        {
                            //01-01-03  换层提升机位置
                            //Update KUn 需要升级下这个ChangeLayer  变成可配置
                            //Update KUn LJ3 更新提升机
                            //string ChangeLayer = "02-04;02-27;30-15;30-04";
                            string ChangeLayer = com.GetDictValue("ChangeLayer");
                            //车导航去起点  判断当前位置在不在起点 5是换层
                            if (rmsVehicles.current_cell != task.Start_cell || (ChangeLayer.Contains(rmsVehicles.current_cell.Substring(3)) && task.task_kind >= 5))
                            {
                                #region  插入指令 空车去起点算路   1.先用空车算法找路  2.找不到用载货算法 
                                string current_cell = rmsVehicles.current_cell;

                                #region    校验current_cell
                                if (string.IsNullOrEmpty(current_cell) || string.IsNullOrEmpty(task.Start_cell))
                                {
                                    return;
                                }
                                #endregion

                                #region    换层的取出真实的层
                                if (ChangeLayer.Contains(rmsVehicles.current_cell.Substring(3)))
                                {
                                    //current_cell = task.Start_cell.Substring(0,2)+rmsVehicles.current_cell;
                                    string startPrefix = task.Start_cell.Substring(0, 2);
                                    current_cell = $"{startPrefix:D2}-{rmsVehicles.current_cell.Substring(3)}";
                                }
                                #endregion

                                #region  生成去起点任务
                                var LayerCurVehial = current_cell.Substring(0, 2);
                                var LayerCurVehialTaskStart = task.Start_cell.Substring(0, 2);

                                //task_kind 5 是换层任务
                                //判断任务是否同层  不同层取消
                                if (LayerCurVehial != LayerCurVehialTaskStart && task.task_kind < 5)
                                {
                                    var Updateremark = "车任务不同层，取消选车";
                                    if (!string.Equals(Updateremark, task.remark))
                                    {
                                        //201是拆分不了的任务
                                        task.remark = Updateremark;
                                        //task.Error_SplitStatus = 207;
                                        await irmstaskRepository.updateRmsStatus(task, 600, 206);
                                    }
                                    return;
                                }
                                else
                                {
                                    #region   换层任务校验 Update KUn 2.0
                                    // 5是换层任务
                                    if (task.task_kind == 5)
                                    {
                                        if (LayerCurVehial != LayerCurVehialTaskStart)
                                        {
                                            var Updateremark = "手动下发的车任务不同层，请取消选车";
                                            if (!string.Equals(Updateremark, task.remark))
                                            {
                                                //Update KUn 2.0
                                                var ErrorStatus = 255;
                                                await commandBus.Execute(new UpdateRMSTaskClueCommand
                                                {
                                                    clueLog = $"任务号{task.Task_no}{Updateremark}",
                                                    clue = Updateremark,
                                                    ErrorSplitStatus = ErrorStatus,
                                                    task = task
                                                });


                                                //旧代码
                                                //task.Error_SplitStatus = 255;
                                                //task.remark = Updateremark;
                                                //await irmstaskRepository.UpdateErrorAndReamrk(task);

                                            }
                                            return;
                                        }
                                    }
                                    #endregion

                                    #region 生成去起点任务  2步
                                    //空车算法 和 避让算法
                                    bool insert = await pLogicAlgorithm.AStarGenerateMoveInstrOfEmptyCar(task, current_cell, task.Start_cell, command);
                                    if (insert == false)
                                    {
                                        #region   日志
                                        //string Message = "****托盘条码：" + task.pallet_barcode + "AStarGenerateMoveInstrOfEmptyCar路径生成失败，调用载货算法重新生成" + ",起点：" + task.Start_cell;
                                        //_logger.LogInformation("DealTaskWithStatus_ToStart****空车选路算法异常" + Message);

                                        _logger.LogInformation($"DealTaskWithStatus_ToStart****空车选路算法异常****托盘条码：{task.pallet_barcode}AStarGenerateMoveInstrOfEmptyCar路径生成失败，调用载货算法重新生成,起点：{task.Start_cell}");
                                                             
                                        #endregion

                                        //移动指令载货算法 当前的RMSTask 大任务  当前车位置  当前起点位置
                                        //insert = await pLogicAlgorithm.AStarGenerateMoveInstr(task, rmsVehicles.current_cell, task.Start_cell);
                                        insert = await pLogicAlgorithm.AStarGenerateMoveInstr(task, current_cell, task.Start_cell);
                                    }
                                    #endregion

                                    #region 纯日志提示部分  
                                    if (insert)
                                    {
                                        #region   任务状态提示日志
                                        //Update KUn 2.0 更新版本日志
                                        var updateRemark = "已生成小车前往取货点";
                                        if (task.remark == "被动避让")
                                        {
                                            updateRemark = "被动避让-已生成小车前往取货点";
                                        }
                                       
                                        if (!string.Equals(task.remark, updateRemark))
                                        {
                                            var ErrorStatus = task.Error_SplitStatus;
                                            if (task.Error_SplitStatus == com.RmsTaskSplitError && task.Error_SplitStatus != 0)
                                            {
                                                ErrorStatus = 0;

                                            }
                                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                                            {
                                                clueLog = $"任务号{task.Task_no}{updateRemark}",
                                                clue = updateRemark,
                                                ErrorSplitStatus = ErrorStatus,
                                                task = task
                                            });
                                        }
                                        #endregion

                                        #region 注释
                                        //task.remark = "已生成小车前往取货点";
                                        //if (task.Error_SplitStatus == com.RmsTaskSplitError && task.Error_SplitStatus != 0)
                                        //{
                                        //    task.Error_SplitStatus = 0;

                                        //}
                                        //await irmstaskRepository.UpdatErrorSplitStatus(task);
                                        #endregion

                                    }
                                    else
                                    {
                                        #region  提示日志
                                        var updateRemark = task.Rms_no + "无法到达起点,或者当前车就在起点请手动处理" + task.Start_cell;
                                        if (!string.Equals(task.remark, updateRemark))
                                        {
                                            var ErrorStatus = 0;
                                            if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                            {
                                                task.Error_SplitStatus = com.RmsTaskSplitError;
                                                _logger.LogInformation(1, "DealTaskWithStatus_ToStart****去起点生成路径算法失败存在货物阻挡更新次数****");
                                            }
                                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                                            {
                                                clueLog = $"任务号{task.Task_no}{updateRemark}",
                                                clue = updateRemark,
                                                ErrorSplitStatus = ErrorStatus,
                                                task = task
                                            });
                                            _logger.LogInformation(1, "DealTaskWithStatus_ToStart****去起点生成路径算法失败存在货物阻挡****");
                                        }
                                        #endregion

                                        #region 注释
                                        //原代码
                                        //var updateRemark = task.Rms_no + "无法到达起点,或者当前车就在起点请手动处理" + task.Start_cell;
                                        //if (!string.Equals(updateRemark, task.remark))
                                        //{
                                        //    task.remark = updateRemark;
                                        //    if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                        //    {
                                        //        //任务异常
                                        //        task.Error_SplitStatus = com.RmsTaskSplitError;
                                        //        _logger.LogInformation(1, "DealTaskWithStatus_ToStart****去起点生成路径算法失败存在货物阻挡更新次数****");
                                        //    }
                                        //    await irmstaskRepository.UpdateErrorAndReamrk(task);
                                        //    //await irmstaskRepository.UpdatErrorSplitStatus(task);
                                        //    _logger.LogInformation(1, "DealTaskWithStatus_ToStart****去起点生成路径算法失败存在货物阻挡****");
                                        //}
                                        #endregion

                                        return;
                                    }
                                    #endregion

                                }

                                #endregion

                                #endregion
                            }
                            else
                            {
                                #region  车正好在起点  或者 人工下的避让任务下错了
                                if (task.task_kind == 100 || task.task_kind == 99)
                                {
                                    if (task.status < 900)
                                    {
                                        task.status = 900;
                                        await irmstaskRepository.updateRmsStatus(task);
                                    }
                                }
                                else
                                {

                                    var UpdateRemark = "四向车到达取货点";
                                    if (!string.Equals(UpdateRemark, task.remark))
                                    {
                                        //当前位置与任务起点相同，更新任务的task=2
                                        //小车取货
                                        task.status = 2;
                                        task.Current_Cell = task.Start_cell;
                                        task.remark = UpdateRemark;
                                        task.update_time = DateTime.Now;
                                        await irmstaskRepository.RmsUpdateCurrentL(task);
                                    }

                                }
                                #endregion

                                #region  给WCS更新任务状态???????
                                //var _wcsTaskRep = await wCSTaskRepository.GetWCSTask();
                                ////判断当前任务是不是在大任务列表中存在
                                //var wcsTask = _wcsTaskRep.AsQueryable().Where (a=>a.tasks_no == task.Task_no).First();

                                //取出当前任务对应的T_Device_Task
                                //var wcsTask = await instructionRepository.GetInstructionByTask_no(Convert.ToInt32(task.Task_no));
                                //if (wcsTask != null)
                                //{
                                //    if (task.wms_flag == null || task.wms_flag == 0)
                                //    {
                                //        //更新到WCS对应的大任务表中
                                //        //   var re =  await com.statusfeedbackTask(wcsTask , 10,serviceProvider);
                                //        await instructionRepository.UpdateStateTask_No(Convert.ToInt32(task.Task_no), InstructionState.Run);
                                //        //修改RMS小任务号
                                //        await irmstaskRepository.UpdateAsyncTaskFlag(task, 1);
                                //    }
                                //}
                                #endregion
                            }
                        }
                        catch (Exception e)
                        {
                            #region  旧代码
                            //task.remark = task.Rms_no + "获取小车位置出错：" + e.Message;
                            //if (task.Error_SplitStatus < com.RmsTaskSplitError)
                            //{
                            //    //任务异常
                            //    task.Error_SplitStatus = com.RmsTaskSplitError;
                            //    await irmstaskRepository.UpdatErrorSplitStatus(task);
                            //}
                            #endregion

                            #region   Update KUn 2.0
                            var Updateremark = task.Rms_no + "获取小车位置出错：" + e.Message;
                            if (!string.Equals(Updateremark, task.remark))
                            {
                                var ErrorStatus = 0;
                                if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                {
                                    ErrorStatus = com.RmsTaskSplitError;
                                }
                                await commandBus.Execute(new UpdateRMSTaskClueCommand
                                {
                                    clueLog = $"任务号{task.Task_no}{Updateremark}",
                                    clue = Updateremark,
                                    ErrorSplitStatus = ErrorStatus,
                                    task = task
                                });

                            }
                            _logger.LogInformation(1, "DealTaskWithStatus_ToStart异常1****" + e.Message);
                            #endregion
                        }
                    }
                }
                #endregion

                #region    4.判断充电任务终点 给当前终点充电Cell解锁  切点事件 注释
                //改成触发切点事件
                //RmsTaskScheduleEvent RmsChargeStatusEvent = new RmsTaskScheduleEvent();
                //RmsChargeStatusEvent.task = task;
                //RmsChargeStatusEvent.UpdateStatus = 0;
                //RmsChargeStatusEvent.EventName = "ChargeLockedClear";
                //// 切点事件   
                //await commandBus.Trigger(RmsChargeStatusEvent, cancellationToken);
                #endregion

            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "DealTaskWithStatus_ToStart异常2****" + ex.Message);
                throw new Exception("DealTaskWithStatus_ToStart异常2", ex);

            }
            finally
            {
                _globalSelectRms.Release();
            }
        }




        /// <summary>
        /// Update  KUn 3.0 20260527  在LJ校验过了
        /// 3.从四向车当前位置，导航去终点    
        /// 从四向车当前位置导航去终点
        /// 导航去终点都是载货的  
        /// 判断如果是出库任务 就不用负载均衡  因为只有一个出库口  让路径重复并且排队？ 还是不排队 双向走互相避让？
        /// 想法是 判断任务数 任务数小于车数 单一最短路径走 ，任务数大于车数 负载均衡走  出库
        /// update KUn 2.0 
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_ToEnd(RMSTasks task, RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {
            try
            {
                //_logger.LogInformation(1,"小车导航去终点****"+ task.Rms_no.ToString()+"***车号***"+ task.Rms_Id.ToString());

                _logger.LogInformation(1, $"小车导航去终点****{task.Rms_no}***车号***{task.Rms_Id}");

             




                #region 1.1 校验当前步骤是不是相等 ook
                var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
                if (curRmstask== null ||curRmstask.status != 3)
                {
                    return;
                }
                #endregion

                #region 新增时间控制 Update KUn 4.0 
                //if (task.LastRmsHandleTime is { } && (DateTime.Now - DateTime.Parse(task.LastRmsHandleTime)).TotalMilliseconds < 3000)
                //{
                //    return;
                //}
                //task.LastRmsHandleTime = DateTime.Now.ToString();
                //await irmstaskRepository.updateRmsLastRmsHandleTime(task);
                #endregion


                #region 
                //为了让避让任务先执行  
                //判断当前车有避让任务  生成去终点的小任务 等避让任务没了在生成
                //找出当前车号的避让任务  带货避让任务 存在避让 任务不进行拆分小任务
                //var currentVeh =   await irmstaskRepository.GetRmsAvoidTaskByVheNO(task.Rms_Id);

                //if (currentVeh.Count() > 0 )
                //{
                //    task.remark = "存在当前车的避让任务,避让任务号："+ currentVeh.First().Task_no;
                //    await irmstaskRepository.UpdateAsyncRemark(task);
                //    return;
                //}
                #endregion

                #region 校验四向车是否有避让任务，有避让任务先不生成去终点的指令(如果要判断避让任务等，必须加上相同车号的条件，条码和车号相等的是避让任务)

                if (task ==null)
                {
                    return;
                }

                //1.先判断当前车有么有避让任务
                //避让任务条码等于车号 TaskKind 大于90  判断当前任务对应的车有没有避让任务  有避让任务就先执行避让任务 
                // var _rmsTaskRep =await irmstaskRepository.GetDevices();
                //取出当前任务中 任务类型是避让任务的 是当前车对应的  （当前车可能有多条任务  避让任务和当前要执行的任务 ） 为了有避让任务先执行避让任务
                // var rmsBrTask = _rmsTaskRep.AsQueryable().Where(a => (a.pallet_barcode == task.Rms_no.ToString() || (a.task_kind > 90 && a.Rms_no == task.Rms_no)) && a.Task_no != task.Task_no).Count();
                //排除自己的所有避让任务
                var _rmsTaskRep = await irmstaskRepository.GetAvoidtask(task);
                var rmsBrTask = _rmsTaskRep.Count();

                if (rmsBrTask > 0)
                {
                    //var a = _rmsTaskRep.First().Task_no;
                    if (task.task_kind < 90)
                    {
                        var updateReamrk = task.Rms_no + "有避让任务，要先执行避让任务";
                        if (!string.Equals(task.remark, updateReamrk))
                        {
                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                            {
                                clueLog = $"任务号{task.Task_no}{updateReamrk}",
                                clue = updateReamrk,
                                task = task
                            });
                            //task.remark = updateReamrk;
                            //await irmstaskRepository.UpdateAsyncRemark(task);
                        }
                      
                        return;
                    }
                    else
                    {
                        //有多条避让任务  要先执小行的 小的执行完了才能执行
                        //判断当前任务号是不是当前车里最小的那个 不是不能执行
                        //Update KUn  3.0多条避让任务 先执行大的 大的完事在小的

                        // 取最大Task_no的那条记录（按Task_no降序排列后取第一条）
                        //var allTasks = _rmsTaskRep.OrderByDescending(t => t.Task_no).FirstOrDefault();

                        //if (allTasks != null)
                        //{
                        //    // 比较当前任务的Task_no是否小于最大的Task_no
                        //    if (allTasks.Task_no > task.Task_no)
                        //    {
                        //        return;
                        //    }
                        //}
                        //update KUn 2.0
                        // 有多条避让任务   先走大的再走小的
                        var allTasks = _rmsTaskRep.Aggregate((max, cur) => cur.Task_no > max.Task_no ? cur : max);
                        allTasks = _rmsTaskRep.Any() ? allTasks : null;
                        //Update KUn 2.0
                        if (allTasks is not null && task is not null && allTasks.Task_no > task.Task_no) { return; }
                    }
                }
                #endregion


                //当前位置与任务终点不相同，判断是否有运动指令，没有则生成
                //var _rmsInstructionsRep = await rmsInstructionsRepository.GetRMSInstructionsList();
                //var instrCount = _rmsInstructionsRep.AsQueryable().Where(a => a.task_no == task.Task_no).Count();

                //大任务号查对应的小任务
                //var instrCount = (await rmsInstructionsRepository.GetRMSInstructionsByTaskNo(task.Task_no)).Count();
                var instrCount = await rmsInstructionsRepository.GetRMSInstructionsCountByTaskNo(task.Task_no);

                //当前任务号的任务不存在
                if (instrCount == 0)
                {
                    //获取四向车当前位置  从车表中取出
                    var rmsVehicles = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(task.Rms_Id));

                    if (rmsVehicles == null)
                    {
                        task.remark = task.Rms_no + "任务丢失小车信息，请手动配置";
                        //Update KUn 3.0 
                        if (task.Error_SplitStatus < com.RmsTaskSplitError && task.Error_SplitStatus != com.RmsTaskSplitError)
                        {
                            //任务异常
                            task.Error_SplitStatus = com.RmsTaskSplitError;
                            await irmstaskRepository.UpdatErrorSplitStatus(task);
                        }
                        return;
                    }
                    else
                    {
                        try
                        {
                            //if (rmsVehicles.current_cell ==null || task.End_Cell==null)
                            //{
                            //    return;
                            //}
                            //Update KUn 3.0
                            bool IsInvalidState() => rmsVehicles.current_cell is null || task.End_Cell is null;
                            if (IsInvalidState()) return;


                            //车当前位置和终点位置对应不上
                            //add for KUn 2.0 判断上报的状态是顶起状态 在发送部分校验
                            if (rmsVehicles.current_cell != task.End_Cell)
                            {
                                #region   载货算法去终点
                                // 插入指令表（四向车坐标可以考虑实时获取，不从数据库里读）
                                //载货去终点算法
                                bool insert = await pLogicAlgorithm.AStarGenerateMoveInstr(task, rmsVehicles.current_cell, task.End_Cell);
                                if (insert)
                                {
                                    var updateRemark = "已生成小车前往送货点";
                                    // 更新业务处理标识为已处理
                                    //task.DealFlag = 1;
                                    if (!string.Equals(updateRemark, task.remark))
                                    {
                                        #region 老咕噜棒子
                                        //task.remark = updateRemark;
                                        //if (task.Error_SplitStatus == com.RmsTaskSplitError)
                                        //{
                                        //    task.Error_SplitStatus = 0;
                                        //}
                                        ////await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
                                        //await irmstaskRepository.UpdateRemarkAndErrorSplitOnly(task);
                                        #endregion

                                        #region  add for KUn 2.0 日志
                                        var ErrorStatus = 0;
                                        if (task.Error_SplitStatus == com.RmsTaskSplitError)
                                        {
                                            ErrorStatus = 0;
                                        }
                                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                                        {
                                            clueLog = $"任务号{task.Task_no}{updateRemark}",
                                            clue = updateRemark,
                                            ErrorSplitStatus = ErrorStatus,
                                            task = task
                                        });
                                        #endregion

                                    }
                                }
                                else
                                {
                                    //string remark = task.Rms_no + "无法到达终点" + task.End_Cell;
                                    //if (task.remark.Contains(remark) == false)
                                    //{
                                    //    task.remark = remark;
                                    //    if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                    //    {
                                    //        //任务异常
                                    //        task.Error_SplitStatus = com.RmsTaskSplitError;
                                    //        await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
                                    //    }
                                    //    return;
                                    //}

                                    var updateRemark = task.Rms_no + "无法到达终点" + task.End_Cell;
                                    if (task.task_kind == 100)
                                    {
                                        var re = await irmstaskRepository.DeleteRmsTask(task);
                                        if (re >0)
                                        {
                                            _logger.LogInformation(1, $"多生成100类型任务删除{task.Task_no}***条码***{task.pallet_barcode}");
                                            //查出当前车号对应的任务类型是100的避让任务
                                           var listCarRmstask =    await irmstaskRepository.GetRmsTaskFromNo(task.Rms_no);
                                            foreach (var itemCarRmstask in listCarRmstask)
                                            {
                                                if (itemCarRmstask.task_kind ==100)
                                                {
                                                    //把对应的车号小任务全删了重新再来一遍
                                                    await rmsInstructionsRepository.DeleteInstructionsTask(itemCarRmstask);
                                                }
                                                
                                            }
                                          
                                            return;
                                        }
                                       
                                    }
                                    if (!string.Equals(updateRemark, task.remark))
                                    {

                                        #region  add for KUn 3.0 日志
                                        var ErrorStatus = 0;
                                        if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                        {
                                            ErrorStatus = com.RmsTaskSplitError;
                                        }
                                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                                        {
                                            clueLog = $"任务号{task.Task_no}{updateRemark}",
                                            clue = updateRemark,
                                            ErrorSplitStatus = ErrorStatus,
                                            task = task
                                        });
                                        #endregion

                                    }
                                    return;





                                }
                                #endregion
                            }
                            else
                            {
                                #region  车就在当前终点 add for KUn 2.0
                                var updateRemark = "四向车到达送货点";
                                if (!string.Equals(updateRemark, task.remark))
                                {
                                    //当前位置与任务起点相同，更新任务的task=4
                                    task.status = 4;
                                    task.Current_Cell = task.End_Cell;
                                    task.remark = updateRemark;
                                    task.update_time = DateTime.Now;
                                    await irmstaskRepository.RmsUpdateCurrentL(task);
                                }
                                #endregion
                                return;
                            }
                        }
                        catch (Exception e)
                        {
                            _logger.LogInformation(1, "DealTaskWithStatus_ToEnd***方法异常***"+e.Message);

                            #region  标记异常
                            string remark = task.Rms_no + "无法到达终点" + task.End_Cell + ";";
                            string remark2 = "获取小车位置出错：";
                            if (task.remark.Contains(remark2) == false)
                            {

                                task.remark += remark2 + e.Message;
                                if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                {
                                    //任务异常
                                    task.Error_SplitStatus = com.RmsTaskSplitError;
                                  
                                }
                                await irmstaskRepository.UpdatErrorSplitStatus(task);
                            }
                            #endregion
                        }
                    }
                }

                //_logger.LogInformation(1, "小车导航去终点方法结束****" + task.Rms_no.ToString() + "***车号***" + task.Rms_Id.ToString());
                _logger.LogInformation(1,$"小车导航去终点方法结束，运单号：{task.Task_no}，车号：{task.Rms_Id}");
            }
            catch (Exception ex)
            {
                _logger.LogInformation(1,"DealTaskWithStatus_ToEnd****导航去终点异常****" + ex.Message);
                throw new Exception("DealTaskWithStatus_ToEnd", ex);
            }
        }


        /// <summary>
        /// 2.小车取货  命令字  3：取货（上升）
        ///      //   98 - 结束充电，97 - 开始充电
        /// Kevin
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_UpToGetGoods(RMSTasks task, RmsTaskScheduleCommand command,CancellationToken cancellationToken)
        {
            try
            {

                #region  1.校验小任务有没有
                var _rmsInstructionsRep = await rmsInstructionsRepository.GetRMSInstructionsByTaskNo(task.Task_no);
                if (_rmsInstructionsRep?.Any() == true)
                {
                    return;
                }
                #endregion

                _logger.LogInformation(1, "UpToGetGoods****小车取货***"+ task.pallet_barcode.ToString());


                #region   2.校验车 信息 1.车信息存在不 2.车在不在起点位置
                //取出当前车 在车表中的信息 ok
                var rmsVehicles = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(task.Rms_Id));
                //当前车在车表中不存在
                if (rmsVehicles == null)
                {
                    task.remark = "任务丢失小车信息，请手动配置";
                    await irmstaskRepository.UpdateAsyncRemark(task);
                    return;
                }
                //车当前位置不在终点位置  （做校验用 正常到这一步车肯定是在终点的）
                if (task.Start_cell != rmsVehicles.current_cell)
                {
                    task.remark = "四向车未到达取货起点，无法生成下降指令，请人工检查四向车当前位置和状态";
                    await irmstaskRepository.UpdateAsyncRemark(task);
                    return;
                }
                #endregion

                // 插入指令表（四向车坐标可以考虑实时获取，不从数据库里读）
                bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, 3);
                if (insert)
                {
                    var updateRemark = "取货步骤";

                    if (!string.Equals(task.remark, updateRemark))
                    {
                        task.remark = updateRemark;
                        _ =await irmstaskRepository.UpdateAsyncRemark(task);
                    }
                }
            }
            catch (Exception ex)
            {
                string Message = ex.Message + ex.StackTrace;
                _logger.LogInformation("DealTaskWithStatus_UpToGetGoods****异常****" + Message);
                //return;
            }

        }


        /// <summary>
        /// 4.小车放货  命令字4 kevin
        /// 97-充电开始  98 -充电结束
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_DownToPutGoods(RMSTasks task, RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {
            try
            {
                #region   1.检验当前大任务存在不存在小任务
                //判断当前任务对应的任务号在小任务表中有么有 有直接返回
                var _rmsInstructionsRep = await rmsInstructionsRepository.GetRMSInstructionsByTaskNo(task.Task_no);
                if (_rmsInstructionsRep?.Any() == true)
                {
                    return;
                }
                #endregion

                #region    2.当前车表的信息
                //取出当前车 在车表中的信息
                var rmsVehicles = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(task.Rms_Id));
                //需要在终点下降
                //RmsVehicles rmsVehicles = _rmsVehiclesRep.CopyNew().AsQueryable().Where(a => a.RmsId == task.RmsId).First();
                //当前车在车表中不存在
                if (rmsVehicles == null)
                {
                    task.remark = "任务丢失小车信息，请手动配置";
                    await irmstaskRepository.UpdateAsyncRemark(task);
                    return;
                }
                #endregion

                #region  3车当前位置不在终点  （补充一个自动删除任务回退到上一步？）
                //车当前位置不在终点位置  （做校验用 正常到这一步车肯定是在终点的）
                if (task.End_Cell != rmsVehicles.current_cell)
                {
                    var updateRemark = "四向车未到达终点，无法生成下降指令，请人工检查四向车当前位置和状态";
                    if (!string.Equals(task.remark, updateRemark))
                    {
                        task.remark = updateRemark;
                        await irmstaskRepository.UpdateAsyncRemark(task);
                    }
                   
                    return;
                }
                #endregion

                #region 4.生成对应的非移动指令
                //充电结束 98    充电开始97  充电任务99
                if (task.task_kind == 98)
                {
                    bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, 6);
                }
                else if (task.task_kind == 97)
                {
                    bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, 5);
                }
                else
                {
                    // 插入指令表（四向车坐标可以考虑实时获取，不从数据库里读）
                    bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, 4);
                }
                #endregion
            }
            catch (Exception ex)
            {
                //StackTrace st = new();
                //string TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
                // string  Message = ex.Message + ex.StackTrace;
                _logger.LogInformation("DealTaskWithStatus_DownToPutGoods****放货任务生成异常****" + ex.Message);
                //return;
            }

        }





        /// <summary>
        /// 600 更换车辆 未送货的取消该车 进行重新分车 ok   没测试到
        /// 1.更新 原库存 重置任务
        /// 取货任务 需要取消的   锁部分会更新
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_ChangeRms(RMSTasks task, RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {
            try
            {
                #region 1.1 校验当前步骤是不是相等
                var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
                if (curRmstask==null ||curRmstask.status != 600)
                {
                    return;
                }
                #endregion

                bool canChangeRms = false;
                //从车表中取出当前车号的 车表的所有信息
                var rms = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(task.Rms_no));
                //如果当前车的状态是600 或者  还是1的状态 就可以把任务取消
                if (task.status == 600) //task.status == 1 || && (task.Error_SplitStatus > 200 && task.Error_SplitStatus < 210)
                {
                    canChangeRms = true;    //取货阶段可以取消
                }
                else if (task.status == com.RmsTaskCanalNeedPutGood)
                {
                    //小车导航去终点 顶升在地位 
                    if (rms != null && rms.current_cell == task.Start_cell)
                    {
                        canChangeRms = true;
                        //需要把货位状态更新回有货
                        await cellCommonRepository.UpdateAsyncCellStatus(task.Start_cell, 1, 1);
                    }
                }

                if (canChangeRms == false)
                {
                    var updateRemark = "送货中，已离开起点，不能变更车辆";
                    if (!string.Equals(task.remark, updateRemark))
                    {
                        task.remark = updateRemark;
                        await irmstaskRepository.UpdateAsyncRemark(task);
                    }

                    return;
                }

                //车在任务起点，不是避让任务，则将货位置为有货 异常有问题的车  这个货位要置为有货
                //车号等于条码号的是避让任务
                if (rms != null && rms.current_cell == task.Start_cell && task.Rms_no.ToString() != task.pallet_barcode)
                {
                    await cellCommonRepository.UpdateAsyncCellStatus(task.Start_cell, 1, 1);
                }

                //1.先更新状态为600
                //task.status = 600;
                //await irmstaskRepository.updateRmsStatus(task, task.status, 0);
                //解锁当前车号锁定所有货位
                await cellCommonRepository.UpdateRunStatusRms(task.Rms_Id);
                _logger.LogInformation(1,"变更车辆***车号:"+ task.Rms_Id.ToString());
                //2. 删除所有指令
                var count = await rmsInstructionsRepository.DeleteInstructionsTask(task);


                //3.取消车号
                task.Rms_Id = 0;
                task.Rms_no = 1000;
                task.remark = "变更车辆";
                await irmstaskRepository.UpdateAsyncRMSIDandNo(task);

                //4.等待1秒
                await Task.Delay(400);

                //5.恢复任务状态为0
                task.status = 0;
                await irmstaskRepository.updateRmsStatus(task);

            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "DealTaskWithStatus_ChangeRms****更换车辆方法异常:" + ex.Message);
                //return;
            }
        }


        /// <summary>
        /// 900 任务取消
        /// 
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_Cancel(RMSTasks task, RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {
            #region 1.1 校验当前步骤是不是相等
            var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
            if (curRmstask== null || curRmstask.status != 900)
            {
                return;
            }
            #endregion


            //删除所有的指令,不能删除已经发送的， 会导致锁定的货位无法释放
            //var deleteInsructionCount = await rmsInstructionsRepository.DeleteInstructionsTask(task);
            var deleteInsructionCount = await rmsInstructionsRepository.DeleteInstructionsFinshTask(task);
            var deleteRmsTask = await irmstaskRepository.DeleteRmsTask(task);

        }





        /// <summary>
        /// 任务完成 999
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_Finish(RMSTasks task, RmsTaskScheduleCommand command, CancellationToken cancellationToken)
        {
            try
            {


                // 删除所有指令 任务完成时候删除所有任务 小任务  和 大任务
                var Inscount = await rmsInstructionsRepository.CompleteInstructionsTask(task);

                var deleteRmsTask = await irmstaskRepository.DeleteRmsTask(task);

                #region  需要把对应的T_BASE_TASK 中的任务 完成 并且把下个任务变ready

                //Relative_task_no  Wms 下发的任务 会对应有当前的 WMS大任务号 Task_Group
                //自己插入的避让任务  是 -1
                //  同时 给下个任务变ready
                //var a = nameof(Instruction.Task);
                //var v = task.Relative_task_no;
                if (task.Relative_task_no != -1)
                {
                    var group = await instructionRepository.GetInstructions((nameof(Instruction.Task), Convert.ToInt32(task.Relative_task_no)));
                    var curVehical = await instructionRepository.GetInstruction((nameof(Instruction.Number), Convert.ToInt32(task.Task_no)));
                    //当前自己的大任务完成
                    await instructionRepository.UpdateState(curVehical.Id, InstructionState.Completed);


                    //var instruction = await instructionRepository.GetInstruction((nameof(Instruction.Number), @event.Instruction.Value));
                    if (curVehical?.Task > 0 && curVehical.Route > 0)
                    {
                        // 当前指令组所有覆盖该路径的指令均完成时，降低路径负载
                        if (!(await instructionRepository.GetInstructions((nameof(Instruction.Task), curVehical.Task)))
                            .Any(i => i.Id != curVehical.Id && i.Route == curVehical.Route && i.State != InstructionState.Completed))
                        {
                            await deviceRepository.LoadRoute(curVehical.Route, -1);
                        }
                    }


                    if (group.Any(i => i.Index > curVehical.Index))
                    {
                        // 后续指令就绪
                        var next = group.First(i => i.Index == curVehical.Index + 1);
                        //下一条任务变成ready
                        await instructionRepository.UpdateState(next.Id, InstructionState.Ready);
                    }
                }


                #endregion



                //任务完成插入历史记录
                //  var returnRes = await rMSTaskHisRepository.InsertRmsTask(task);

                #region 任务完成时，判断是否属于不能停车的位置   只有大任务是放货完成才能走

                //终点 起点站台都设置成不能停车   还有特殊的一些点位？？？？
                var notStop = com.GetDictValue("不能停车");

                //终点是出库站台的需要进行避让任务 
                if (string.IsNullOrEmpty(notStop) == false && notStop.Contains(task.End_Cell) == true)//&& task.status == 4
                {

                    //查出车表中当前车的信息
                    var rms = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(task.Rms_no));

                    if (rms != null && task.End_Cell == rms.current_cell)
                    {
                        //任务完成，且车坐标与终点坐标一致， 同步方法
                        var re = await biRang.IdleRmsEvasionTask(task, task.Rms_no.ToString());

                        if (re == true)
                        {
                            //生成避让任务  正常需要增加个历史避让任务表 或者 日志去记录这件事情   待补充
                        }
                        else
                        {
                            //如果存在不能避让的点  空车不能避让  加个日志吧      目前看不存在不能避让点    逻辑待补充
                        }
                    }
                }
                #endregion

            }
            catch (Exception ex)
            {

                _logger.LogInformation("DealTaskWithStatus_Finish****异常****" + ex.Message);
                //return;
            }

        }






    }
}
