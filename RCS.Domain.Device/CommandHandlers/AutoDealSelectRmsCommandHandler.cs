using AutoMapper;
using Google.Protobuf.Compiler;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static System.Collections.Specialized.BitVector32;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// Kevin RMS大任务完成
    /// </summary>
    public sealed class AutoDealSelectRmsCommandHandler(
        ILogger<AutoDealSelectRmsCommandHandler> logger,     // 日志
        ICommandBus commandBus,                       // 命令总线
        IServiceProvider serviceProvider,
        INotification notificationEvents,
        IRMSTaskRepository irmstaskRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        AStar astart,
        PLogicAlgorithm pLogicAlgorithm,
        ICellCommonRepository cellCommonRepository,
        IRmsInstructionsRepository rmsInstructionsRepository,
        //IRMSTaskHisRepository rMSTaskHisRepository,
        CommonOption com,
        //BiRang biRang,
        CGetInfo cGetInfo,
        IInterfaceService interfaceService,
        IRmsChangeLayerRepository rmsChangeLayer,
        IDeviceRepository deviceRepository
        //IInstructionRepository instructionRepository,
        //IWcsDevieRepository wcsDevieRepository,
        //AutoBettey bettey,
        //IDeviceRepository deviceRepository
    ) : CommandHandler<AutoDealSelectRmsCommand>
    {

        /// <summary>
        /// 处理程序   选车JOB
        /// </summary>
        /// 
        private static readonly SemaphoreSlim _globalTaskLockSelectRms = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim _globalTaskLock11 = new SemaphoreSlim(1, 1);


        /// <summary>
        /// 外层可以并发    内层加锁了   升级哈希分桶锁
        /// 20251226 优化写法后的2.0版本 KUn
        /// 这个分布式锁 只锁内部的
        /// </summary>
        /// <param name="command"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public override async Task Handle(AutoDealSelectRmsCommand command, CancellationToken cancellationToken)
        {
            //await _globalTaskLockSelectRms.WaitAsync(cancellationToken);   锁加在内层了    双层锁有互锁存在 FIFO原则

            //Update for KUn 错误日志标记 20251218
            var orderId = 1L;
            try
            {
                //移库>出库>入库>倒库    3移库 2出库 1入库  0倒库

                #region 找出RMS任务列表中的所有的大任务  
               List<RMSTasks> allRmsTask = await irmstaskRepository.GetDevicesSelectRMSList();
                List<RMSTasks> needToRemove = new List<RMSTasks>();
                if (!allRmsTask.Any())
                {
                    return;
                }
                #endregion

                #region 1.空托盘优先共给  RCS部分优先执行任务配置  类似于空托盘提前供给  优化
                //string kongtuoGongji = "01-07-27;01-15-27";
                //string emptyTrayPriorityTasks = com.TopPriority;


                var emptyTrayPriorityTasks = string.IsNullOrWhiteSpace(com.TopPriority) ? Array.Empty<string>(): com.TopPriority.Split(';', StringSplitOptions.RemoveEmptyEntries);

                //加ToList 是及时查询 并且LINQ的用的时候查询的特性
                var kongtuoGongjilist = allRmsTask.Where(a => emptyTrayPriorityTasks.Contains(a.End_Cell, StringComparer.Ordinal)).OrderBy(a => a.create_time).ToList();
                if (kongtuoGongjilist.Any() == true)
                {
                    foreach (var task in kongtuoGongjilist)
                    {
                        orderId= task.Task_id;
                        //Rmstask 表
                        await DealOneTaskStatusS(task, command, cancellationToken);
                    }
                }

                if (kongtuoGongjilist.Any())
                {
                    //lock (allRmsTask) // 锁专用对象，而非集合本身
                    //{
                    // 优化后（HashSet）：总时间复杂度 O(M + N)（N=转HashSet的开销，M=RemoveAll遍历开销）
                    var processedTaskIds = new HashSet<long>(kongtuoGongjilist.Select(t => t.Task_id)); // 假设Task有唯一Id  // O(N)
                    allRmsTask.RemoveAll(task => processedTaskIds.Contains(task.Task_id)); // O(M)

                    // 若Task无唯一Id，退而求其次：
                    //allRmsTask.RemoveAll(task => kongtuoGongjilist.Contains(task));
                    //}
                }

                //
                //lock (allRmsTask)
                //{
                //    allRmsTask.RemoveAll(a => kongtuoGongjilist.Contains(a));
                //}
                #endregion

                #region 2.处理 优化  优先回库任务 空托回库的  不优先回影响出库这一类

                //回库站台定义的想法 有空盘回库流程  
                //四向车对应的都是坐标  坐标是Z-X—Y Z是层 X 是排 Y是列
                //string rukuAndHuiku =  com.huikuConveyorCellCode;
                string []rukuAndHuiku = string.IsNullOrWhiteSpace(com.huikuConveyorCellCode)?Array.Empty<string>():com.huikuConveyorCellCode.Split(";",StringSplitOptions.RemoveEmptyEntries);
                //处理入库任务和回库的任务，按时间排序
                //不进行延时查询  不利用LINQ特性
                //var rukuAndhuikuTasklist = allRmsTask.Where(a => rukuAndHuiku.Contains(a.Start_cell)).OrderBy(a => a.create_time);

                var rukuAndhuikuTasklist = allRmsTask.Where(a => rukuAndHuiku.Contains(a.Start_cell, StringComparer.Ordinal)).OrderBy(a => a.create_time).ToList();


                if (rukuAndhuikuTasklist.Any() == true)
                {
                    foreach (var task in rukuAndhuikuTasklist)
                    {
                        orderId = task.Task_id;
                        //Rmstask 表
                        await DealOneTaskStatusS(task, command, cancellationToken);
                    }
                }

                //优化更新
                if (rukuAndhuikuTasklist.Any())
                {
                    // 用HashSet存储已处理任务ID（O(1)查找效率）
                    var processedTaskIds = new HashSet<long>(rukuAndhuikuTasklist.Select(t => t.Task_id));

                    //lock (allRmsTask) // 锁定专用对象，而非集合本身
                    //{
                        // RemoveAll+HashSet：时间复杂度从O(n²)降为O(n)
                       allRmsTask.RemoveAll(task => processedTaskIds.Contains(task.Task_id));
                    //}
                }

                //lock (allRmsTask)
                //{
                //    allRmsTask.RemoveAll(a => rukuAndhuikuTasklist.Contains(a));

                //}

                #endregion

                #region 4.出库任务，先找到可用的车，给每个车找一个最近的任务，如果附近没有任务，则不分配    新调整过 调整顺序是3

                //出库逻辑 是先用车找 任务
                //出库任务逻辑    分了2块写的  1.一个加急处理下 已经分车了 但是还没执行的任务    2.是处理没分车的出库任务

                #region  1.同组货位有车  优先选车  出库移库  车就在货位底下的
                // 找出 RMSTasks 表中所有的 RmsId  取出所有任务  没条件的 
                var taskRmsIds = (await irmstaskRepository.GetDevicesSelectRMSList()).Select(t => t.Rms_Id).ToList();

                //查出车表中所有的车 list集合
                var _rmsVehiclesRep = await rmsvehiclesRepository.GetRMSVehicleList();

                // 找出所有没任务的车 
                List<Rms_vehicles> rmsList = _rmsVehiclesRep.AsQueryable().Where(v => !taskRmsIds.Contains(v.rms_id) && v.auto == 1)
                                            .OrderByDescending(v => v.rms_id)
                                            .ToList();


                //找出没分车的 出库任务 ，出库任务类型是2 按任务号小到大遍历
                var chukuTask = allRmsTask.Where(a => a.Rms_Id == 0 && (a.task_kind == 2 || a.task_kind == 3)).OrderBy(a => a.Task_no).ToList();

                //创建个货位集合存储 没选车的任务 起点的货位信息行
                //遍历出库任务 将出库任务起点 加到集合   
                List<WCSCELL> chukuStartCell = new();
                foreach (var ck in chukuTask)
                {
                    var c = com.GetCellFromZXY(ck.Start_cell);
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
                    var rmsCell = com.GetCellFromZXY(idleRms.current_cell);

                    if ((rmsCell?.group_cell, string.IsNullOrWhiteSpace(rmsCell?.group_cell)) is (_, true)) continue;


                    //找出出库任务起点货位  和  车货位组    是在同一个货位组的
                    var sameGroup = chukuStartCell.Where(a => a.group_cell == rmsCell.group_cell);
                    //跟车有同一个货位组的  出库任务 同组货位的  先找出同组货位有没有其他车正在干活  有移除当前 chukuStartCell 
                    //同组货位优先选车的

                    if (sameGroup?.Any() == true)
                    {
                        string strTempGroupCell = string.Empty;
                        foreach (var ta in sameGroup)
                        {
                            if (strTempGroupCell != ta.group_cell)
                            {
                                strTempGroupCell = ta.group_cell;
                                //判断当前货位组是否有正在执行的出库任务 (执行顺序 没执行到去送货的)
                                //取出当前货位组的所有货位
                                var strAllSameCell = com.GetAllSameGroupString(ta.group_cell);
                                var currentSameGroupHaveRun = chukuTask.Where(a => a.status == 0).ToList();
                                //bug 笔误  没有出库的会没有同组货位
                                if (strAllSameCell != null)
                                {
                                    currentSameGroupHaveRun = chukuTask.Where(a => strAllSameCell.Contains(a.Start_cell) && a.status == 0).ToList();

                                    if (currentSameGroupHaveRun?.Any() == true)
                                    {
                                        //移除当前货位组的 所有起点任务   查出当前货位组对应的所有货位
                                        // chukuStartCell.Except(com.GetAllSameGroup(ta.group_cell));
                                        sameGroupHaveRmsAndTask.Add(ta.cell_code);

                                    }
                                }
                            }
                            else
                            {
                                continue;
                            }

                        }
                        string Message = "RMSTask** 出库任务同货位组有车**任务起点：" + sameGroup.First().cell_code + "****车坐标：" + rmsCell.cell_code;
                        logger.LogInformation(1, Message);
                    }
                }


                //车所在的通道有任务 从任务号小到大执行  移库的先执行完事了
                List<RMSTasks> aheadChukuTaskList = allRmsTask.Where(a => sameGroupHaveRmsAndTask.Contains(a.Start_cell) && (a.task_kind == 2 && a.task_kind == 3)).OrderBy(a => a.Task_no).ToList();
                foreach (var task in aheadChukuTaskList)
                {
                    orderId = task.Task_id;
                    await DealOneTaskStatusS(task, command, cancellationToken);
                }
                //lock (allRmsTask)
                //{
                if (aheadChukuTaskList?.Any() == true)
                {
                    var processedTaskIds = new HashSet<long>(aheadChukuTaskList.Select(a => a.Task_id));
                    allRmsTask.RemoveAll(task => processedTaskIds.Contains(task.Task_id));
                }

                //allRmsTask.RemoveAll(a => aheadChukuTaskList.Contains(a));

                //}


                #endregion

                #region  2.用车选就近出库选车
                List<string> startNearHaveRms = new();
                //写就近选车    就近选车逻辑是 每次找当前货位组的 任务号最小那个
                //取出所有空闲车
                List<Rms_vehicles> nearbyIdle = _rmsVehiclesRep.AsQueryable().Where(v => !taskRmsIds.Contains(v.rms_id) && v.auto == 1)
                                           .OrderByDescending(v => v.rms_id)
                                           .ToList();
                //取出当前的未执行任务
                var chukuNearbyIdle = allRmsTask.Where(a => a.Rms_Id == 0 && (a.task_kind == 2 || a.task_kind == 3)).OrderBy(a => a.Task_no).ToList();

                List<WCSCELL> chukuStartCellNearBy = new();
                List<WCSCELL> needToRemoveNearBy = new();
                foreach (var ck in chukuNearbyIdle)
                {
                    var c = com.GetCellFromZXY(ck.Start_cell);
                    //  剔除移库任务号小的没执行的同通道的出库任务  
                    var strAllSameCell = com.GetAllSameGroupString(c.group_cell);
                    if (strAllSameCell?.Any() == true)
                    {
                        var currentSameGroupHaveRun = allRmsTask.Where(a => strAllSameCell.Contains(a.Start_cell) && a.status < 3 && a.Task_id < ck.Task_id && (a.task_kind == 2 || a.task_kind == 3)).ToList();
                        if (c != null && currentSameGroupHaveRun.Any()==false)
                        {
                            chukuStartCellNearBy.Add(c);
                        }
                    }
                }
                //剔除同组外侧没执行的移库的任务起点
                //  chukuStartCellNearBy.Except(needToRemoveNearBy);
                foreach (var idleRms in nearbyIdle)
                {
                    //取出车当前位置的货位表中的信息
                    var rmsCell = com.GetCellFromZXY(idleRms.current_cell);

                    if (rmsCell is var _ and not { }) continue;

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
                                if (Math.Abs(xxx) <= 4 && Math.Abs(yyy) <= 4)
                                {
                                    //判断当前货位组是否有正在执行的出库任务 (执行顺序 没执行到去送货的)
                                    //取出当前货位组的所有货位
                                    //var strAllSameCell = com.GetAllSameGroupString(ckStart.group_cell);
                                    //var currentSameGroupHaveRun = allRmsTask.Where(a => strAllSameCell.Contains(a.Start_cell)).ToList();// && a.status < 3
                                    //if (currentSameGroupHaveRun?.Any()==true)
                                    //{
                                    startNearHaveRms.Add(ckStart.cell_code);
                                    string Message = "出库任务****起点附近有车****任务起点：" + ckStart.cell_code + "#车坐标：" + rmsCell.cell_code;
                                    logger.LogInformation(1, Message);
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
                    await DealOneTaskStatusS(task, command, cancellationToken);
                }
                //lock (allRmsTask)
                //{

                if (aheadSameGroupChukuTaskList?.Any() ==true)
                {
                    var processedTaskIds = new HashSet<long>(aheadSameGroupChukuTaskList.Select(a => a.Task_id));
                    allRmsTask.RemoveAll(task => processedTaskIds.Contains(task.Task_id));
                }
                    //allRmsTask.RemoveAll(a => aheadSameGroupChukuTaskList.Contains(a));

                //}



                #endregion

                #endregion

                #region 3.处理 出库任务  判断任务先后顺序 是判断同层的任务号小的先走  1.有同组货位的判断同通道的   2.没有同组货位判断有无别的货位组小的 

                //string chuku = com.chukuConveyorCellCode;
                string[] chuku = string.IsNullOrWhiteSpace(com.chukuConveyorCellCode) ? Array.Empty<string>() : com.chukuConveyorCellCode.Split(";", StringSplitOptions.RemoveEmptyEntries);

                //var chukuCellCodes = string.IsNullOrWhiteSpace(com.chukuConveyorCellCode)? new HashSet<string>(StringComparer.Ordinal): new HashSet<string>(com.chukuConveyorCellCode.Split(";", StringSplitOptions.RemoveEmptyEntries),StringComparer.Ordinal );

                var daokuTaskList = allRmsTask.Where(a => chuku.Contains(a.End_Cell, StringComparer.Ordinal) == false).OrderBy(a => a.create_time).ThenBy(a => a.Task_no).ToList();//.ThenByDescending(a => a.task_kind)

                //var daokuTaskList = allRmsTask .Where(a => !chukuCellCodes.Contains(a.End_Cell)).OrderBy(a => a.create_time) .ThenBy(a => a.Task_no).ThenByDescending(a => a.task_kind).ToList();

                if (daokuTaskList.Any() == true)
                {

                    if (needToRemove != null)
                    {
                        needToRemove.Clear();
                    }

                    foreach (var task in daokuTaskList)
                    {
                        //if (task.status != 0)
                        //{
                        //    await DealOneTaskStatusS(task, command, cancellationToken);
                        //    needToRemove.Add(task);
                        //}
                        //else
                        //{
                        //取出当前出库任务的所有同组货位   判断同组货位里有没有比他任务号小的任务没执行
                        //
                        var aheadCell = com.GetCellFromZXY(task.Start_cell);
                        //var strAllSameCell = com.GetAllSameGroupString(aheadCell.group_cell);
                        var strAllSameCell = aheadCell != null ? com.GetAllSameGroupString(aheadCell.group_cell) : null;
                        var moreLittleTask = daokuTaskList.Where(a => a.Task_no < task.Task_no && a.status == 0 && a.Start_Z == task.Start_Z).ToList();
                        if (strAllSameCell != null)
                        {

                            moreLittleTask = daokuTaskList.Where(a => strAllSameCell.Contains(a.Start_cell) && a.Task_no < task.Task_no && a.status == 0 && a.Start_Z == task.Start_Z).ToList();
                        }

                        if (moreLittleTask?.Any() == false)
                        {
                            orderId = task.Task_id;
                            await DealOneTaskStatusS(task, command, cancellationToken);
                            needToRemove.Add(task);
                        }
                        //}
                    }
                }

                if (needToRemove.Any())
                {

                    // 提取已执行任务ID到HashSet（O(1)查找）
                    var processedTaskIds = new HashSet<long>(needToRemove.Select(t => t.Task_id));

                    //lock (allRmsTask) // 锁定专用对象，而非集合本身
                    //{
                    allRmsTask.RemoveAll(task => processedTaskIds.Contains(task.Task_id));
                    //}

                }

                //allRmsTask.RemoveAll(a => daokuTaskList.Contains(a));
                //lock (allRmsTask)
                //{
                //    allRmsTask.RemoveAll(a => needToRemove.Contains(a));
                //}
                #endregion

                #region 3.1新增 处理入库任务，入库任务在出库任务完成空闲车方法有携带逻辑

                //回库站台定义的想法 有空盘回库流程  这个空盘回库  不回 影响实料出库   
                //四向车对应的都是坐标  坐标是Z-X—Y Z是层 X 是排 Y是列
                //string InBound = com.rukuConveyorCellCode ;
                //string [] InBound = string.IsNullOrWhiteSpace(com.rukuConveyorCellCode) ?Array.Empty<string>():com.rukuConveyorCellCode.Split(";",StringSplitOptions.RemoveEmptyEntries);

                var InBound = string.IsNullOrWhiteSpace(com.rukuConveyorCellCode)? new HashSet<string>(StringComparer.Ordinal) : new HashSet<string>(com.rukuConveyorCellCode.Split(";", StringSplitOptions.RemoveEmptyEntries),StringComparer.Ordinal);


                //处理入库任务和回库的任务，按时间排序， 
                var InBoundlist = allRmsTask.Where(a => InBound.Contains(a.Start_cell,StringComparer.Ordinal)).OrderBy(a => a.create_time).ToList();

                if (InBoundlist.Any() == true)
                {
                    foreach (var task in InBoundlist)
                    {
                        orderId = task.Task_id;
                        //Rmstask 表
                        await DealOneTaskStatusS(task, command, cancellationToken);
                    }
                }
                //lock (allRmsTask)
                //{
                if (InBoundlist.Any())
                {
                    var processedTaskId = new HashSet<long>(InBoundlist.Select(a=>a.Task_id));
                    allRmsTask.RemoveAll(task => processedTaskId.Contains(task.Task_id));
                }

                    //allRmsTask.RemoveAll(a => InBoundlist.Contains(a));

                //}
                #endregion

                #region  5.处理剩余的移库任务
                //处理剩余的出库任务，按时间排序，  先安时间升序  然后在按优先级降序（可以调整为 优先级在前  决定权在WMS 如果WMS下的是按顺序的其实就一样了）
                var chukuTaskList = allRmsTask.Where(a => chuku.Contains(a.End_Cell,StringComparer.Ordinal) && a.task_kind == 3).OrderBy(a => a.create_time).ThenBy(a => a.Task_no).ThenByDescending(a => a.task_level).ToList();

                if (chukuTaskList.Any() == true)
                {
                    foreach (var task in chukuTaskList)
                    {
                        orderId = task.Task_id;
                        await DealOneTaskStatusS(task, command, cancellationToken);
                    }


                    var processedTaskIds = new HashSet<long>(needToRemove.Select(t => t.Task_id));
                    allRmsTask.RemoveAll(task => processedTaskIds.Contains(task.Task_id));
                }
               


                //lock (allRmsTask)
                //{
                //    allRmsTask.RemoveAll(a => chukuTaskList.Contains(a));
                //}

                #endregion

                #region  6.剩下的任务
                //如果还有其他任务，则处理
                if (allRmsTask.Count > 0)
                {
                    foreach (var task in allRmsTask)
                    {
                        orderId = task.Task_id;
                        await DealOneTaskStatusS(task, command, cancellationToken);
                        logger.LogInformation(1, "AutoDealSelectRmsCommandHandler****当前处理剩下的任务****{Task_no}:" , task.Task_no.ToString());
                    }
                }
                #endregion

            }
            catch (Exception ex)
            {
                logger.LogWarning(1, "AutoDealSelectRmsCommandHandler选车方法异常****:{exception:ToString}***异常任务***{orderId}***", ex,orderId);
                //logger.LogInformation(1,"AutoDealSelectRmsCommandHandler方法异常****:" + ex.Message);
                await commandBus.Notify("DealOneTaskStatus", ex.Message);
            }
            finally
            {
                //_globalTaskLockSelectRms.Release();
            }
        }

        private readonly ConcurrentDictionary<string, SemaphoreSlim> _taskSemaphores = new();
        private readonly int _semMaxConcurrency = 1;
        /// <summary>
        /// 处理四向车的大任务，对应任务状态不同的状态标识，处理对应的逻辑
        /// Update 20251229 2.0
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> DealOneTaskStatusS(RMSTasks task, AutoDealSelectRmsCommand command, CancellationToken cancellationToken)
        {

            var taskNoLocked = task.Task_no.ToString();
            var sem = _taskSemaphores.GetOrAdd(taskNoLocked, _ => new SemaphoreSlim(1, 1));
            bool lockAcquired = false;
          

            // 对单个任务的处理加锁（可选，根据实际并发强度调整）
            //await _globalTaskLock11.WaitAsync();
                lockAcquired = await sem.WaitAsync(0, cancellationToken);
                if (!lockAcquired)
                {
                    logger.LogInformation(1, $"任务号{taskNoLocked}正在处理中，丢弃本次当前任务号的选车，杜绝重复执行");
                    return false;
                }

                logger.LogInformation(1, $"DealOneTaskStatusS****初始化选车****Task_no:{task.Task_no}");
                //检验任务无状态  
                if (task.status != 0)
                {
                    //logger.LogInformation(1,"任务{TaskNo}已处理，跳过", task.Task_no.ToString());
                    logger.LogInformation(1, $"任务Task_no:{task.Task_no}已处理，跳过");
                    return true;
                }
                //status 任务步骤
                switch (task.status)
                {
                    case 0:
                        // 任务初始化,选车
                        await DealTaskWithStatus_SelectRms(task, command, cancellationToken);
                        break;
                    default:
                        break;
                }

                //_globalTaskLock11.Release();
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


        //private static readonly SemaphoreSlim _globalSelectRms = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 处理初始化生成的任务  选车  okk  
        /// 选车就是一个车一个任务 不会多车
        /// 
        /// 选车都是满载 按照满载算法
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        private async Task DealTaskWithStatus_SelectRms(RMSTasks task, AutoDealSelectRmsCommand command, CancellationToken cancellationToken)
        {

            // 1.增加 有每层固定出库口任务执行   这种入库任务不进行选车 ??????
            //提示有出库任务正在执行，出库任务就近选车，等待位置和终点位置车去携带  入库任务，在终点送货完成时候触发
            //增加这想法逻辑   没有出库任务就正常选车
            //await _globalSelectRms.WaitAsync(cancellationToken);


            logger.LogInformation(1, $"DealTaskWithStatus_SelectRms1进入选车方法****Task_no:{task.Task_no}");

            #region 控制多线程
            if (task.status !=0)
            {
                return;
            }
            #endregion


            #region 1.1 校验当前步骤是不是相等
            var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
            if (curRmstask ==null ||curRmstask.status != 0)
            {
                return;
            }
            #endregion

            try
            {
                //测试
                //1.typeof()
                //2.str.GetType()\
                //3.Type.GetType()
                //4.Activator.CreateInstance(userType);  创造无参构造方法
                //5.ConstructorInfo ctor = personType.GetConstructor(new[] { typeof(string), typeof(int) });
                //object person3 = ctor.Invoke(new object[] { "李四", 25 });
                //Person p3 = (Person)person3;
                // 6.动态访问属性（PropertyInfo）
                //7. 动态调用方法（MethodInfo）
                //8. 读取自定义特性（Attribute）
                //9.操作程序集（Assembly）
                //Type intType = typeof(int);
                //Type stringType = typeof(string);
                //Type type1 = Type.GetType("System.String");

                #region   选车逻辑

                #region   1.校验当前任务是否分车
                var currentVechicleFind = await irmstaskRepository.CheckVehical(task.Task_no);
                if (currentVechicleFind?.Any() == false)
                {
                    return;
                }
                #endregion  

                #region   2.变量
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
                //rmsTaskID.Any(x=>x==a.rms_id)
                List<Rms_vehicles> rmsList = _rmsVehiclesRep.Where(a => !rmsTaskID.Contains(a.rms_id) && a.auto == 1 && a.hand_status == 1 && a.rms_id != task.CannelVehical).OrderByDescending(a => a.rms_id).ToList();
               
                //任务的起始层
                int startLayer = task.Start_Z;
                //任务的结束层
                int endLayer = task.End_Z;

                #endregion


                //空闲车的选车逻辑
                if (rmsList.Count > 0)
                {

                    #region 1.找出跟任务同层的可用空闲的全部车辆（包括电池电量正常的，自动的，无报警的） ，找出所有在线且同层的车  报警和状态不正常的不能选
                   
                    // 1. 先选出所有可用空闲的空车
                    List<Rms_vehicles> allUseFullVehicle = new();

                    //取出所有可用车 排除 状态异常 不同层 电量低  正在充电得车

                    foreach (var rms in rmsList)
                    {
                        //  Z-X-Y   Z-层  X-排  Y-列 01-02-03  层
                        //int vehicleLayer1 = Convert.ToInt32(rms.current_cell.Substring(0, 2));

                        //1.取出当前车的层   只判断同层的车
                        //Update KUn
                        int vehicleLayer = Convert.ToInt32(rms.current_layer);
                        if (vehicleLayer != startLayer)
                        {
                            continue;
                        }


                        //2.四向车PLC自动状态检测  2.软件允许接收任务    3.PLC车辆连接状态（预留补充在PLC连接不上的时候修改数据库状态）
                        //Update KUn
                        var re2 = await com.CheckRmsAutoUseful(rms.rms_name, serviceProvider);
                        if (re2 == false)
                        {
                            continue;
                        }


                        //3.排除电量低的 低于40的 和正在充电 电量低于百分之5的  Update KUn
                        var re = com.CheckBatteyUsefulStatus(rms, out string err);
                        if (re == 0)
                        {
                            continue;
                        }

                        //4.PLC排除车报警的 FaultState
                        var devinfo = cGetInfo.GetDeviceInfo(rms.rms_id);
                        if (devinfo.FaultState == 0)
                        {
                            continue;
                        }
                        if (devinfo.SplitByte_0 == 1)
                        {
                            continue;
                        }
                        //5.PLC低电量报警的也要排除
                        if (devinfo.LowBattery == 1)
                        {
                            continue;
                        }


                        //6.判断当前车有没有已经选中的任务   待升级

                        //取出当前车对应的所有任务
                        var RmstaskCount = await irmstaskRepository.GetCurrentVehicleTask(Convert.ToInt32(rms.rms_id));

                        //查下IO_control没换层任务
                        var IOControlMessage = await interfaceService.SyncOutput("WMS", "ChangeLayer", null, null, Convert.ToInt32(rms.rms_id));

                        if (RmstaskCount.Count() != 0 || IOControlMessage == null || Convert.ToInt32(IOControlMessage) != 0)
                        {
                            continue;
                        }

                        allUseFullVehicle.Add(rms);
                    }
                    #endregion

                    #region  2.保留空车逻辑限制，当前层保留一台空车 2.0 Update KUn 
                    //场景：实料出库会产生空托盘，如果空托没回库，实料就不能出库，那车就被出库得任务占用了
                    //所以空托回库口如果是有货且报警的情况下，并且空闲可用车数只为1的情况，这台车就不能进选车逻辑
                    //预留下当前站台恢复了能回去的车   只判断出库任务
                    if (endLayer == 1 && allUseFullVehicle.Count == 1 && task.task_kind == 2)
                    {
                        //var chackStation = "22108";
                        var chackStation = com.GetDictValue("保留空车站台");
                        if (!string.IsNullOrWhiteSpace(chackStation))
                        {
                            var device = await deviceRepository.GetDevice(chackStation);
                            if (device.Parameter.TryGetValue("connection", out var c))
                            {
                                var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                                var connection = default(IDeviceConnection);
                                connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{c}")) as IDeviceConnection;
                                var response = await connection.Read(chackStation).ContinueWith(t => (t.Exception as object) ?? t.Result, cancellationToken);

                                var data = response == null ? null : await driver.DecodeInput(device, response as byte[]);

                                if (data != null)
                                {
                                    string strState = data.Value<string>("state");
                                    string strSensor = data["raw"].Value<string>("sensor");
                                    int faultCode1 = Convert.ToInt32(strSensor);
                                    int[] bits1 = new int[8];
                                    for (int i = 0; i < 8; i++)
                                    {
                                        int mask = 1 << i;
                                        bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;

                                    }
                                    if (bits1[0] == 1 && Convert.ToInt32(strState) >= 30)
                                    {
                                        var UpdateRemark = "空托盘垛入库保留空车,当前空托盘输送故障" + chackStation;

                                        //同事Scope  管理   规避死锁
                                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                                        {
                                            clueLog = $"任务号{task.Task_no}{UpdateRemark}",
                                            clue = UpdateRemark,
                                            task = task
                                        });

                                        //if (!string.Equals(UpdateRemark, task.remark))
                                        //{
                                        //    task.remark = UpdateRemark;
                                        //    await irmstaskRepository.UpdateAsyncRemark(task);
                                        //}
                                        return;
                                    }
                                }
                            }
                        }
                    }
                    #endregion

                    #region  2.1新增 即入又出限制 新增保证空闲车思路  如果当前层既有入库任务  也有出库任务  出库任务数到达一定比例后 就不在选车出库，保留入库车辆
                    if (task.task_kind == 2)
                    {
                        //利用当前层   判断当前层的入库任务  到库口的在判断
                        var InBoundTasks = await irmstaskRepository.AllInboundTaskThroughLayers(task.End_Z, 1);
                        //如果存在当前层的入库任务  同时出库任务当前层已经分车任务数大于等待基数  所有出库站台的对应的出库任务
                        //利用 配置表 出库物流线  取  
                        //出库最大等待百分比   占用百分比
                        if (InBoundTasks.Count > 0)
                        {
                            //判断当前层正在执行的出库任务的数量
                            //当前层已经选车的出库任务数量
                            var assignedOutTask = await irmstaskRepository.AllSelectCarTaskThroughLayers(task.End_Z, 2);
                            //取出当前层所有车数
                            var currentVehical = _rmsVehiclesRep.Where(a => a.current_layer == task.End_Z).Count();
                            int taskCount = assignedOutTask.Count();

                            if (currentVehical > 0 && taskCount > 0 && (taskCount * 1.0d / currentVehical * 100.0d) is var actualPercent
                             && actualPercent >= (double.TryParse(com.GetDictValue("出库最大等待百分比")?.Trim().Replace("%", ""), out var threshold) && threshold > 0d ? threshold : 50.0d))
                            {
                                string cheackReamrk = $"当前层出库车辆占用过多，请稍后!";
                                if (!string.Equals(task.remark, cheackReamrk))
                                {
                                    await commandBus.Execute(new UpdateRMSTaskClueCommand
                                    {
                                        clueLog = $"任务号{task.Task_no}当前层出库车辆占用过多，请稍后!",
                                        clue = "当前层出库车辆占用过多，请稍后!",
                                        task = task
                                    });

                                }
                              
                                return;
                            }


                            //double percentVal = 0.0;
                            //if (currentVehical > 0 && taskCount > 0)
                            //{
                            //    percentVal = Math.Round(taskCount * 100.0 / currentVehical, 1);

                            //    //最大出库百分比
                            //    var outboundMaxWaitPercentage = com.GetDictValue("出库最大等待百分比");

                            //    double outboundMaxWaitPercent = double.TryParse(outboundMaxWaitPercentage, out var tempVal) && tempVal > 0 ? tempVal : 50.0;
                            //    if (percentVal >= outboundMaxWaitPercent)
                            //    {
                            //        var UpdateRemark = "当前层出库车辆占用过多，请稍后!";

                            //        await commandBus.Execute(new UpdateRMSTaskClueCommand
                            //        {
                            //            clueLog = $"任务号{task.Task_no}{UpdateRemark}",
                            //            clue = UpdateRemark,
                            //            task = task
                            //        });

                            //        return;
                            //    }
                            //}
                        }
                    }
                    #endregion

                    #region   2.当前层  没有车   等待选车
                    //本层没有车的  对应任务标记信息   
                    //本层没有可用车   这只做提示 不做触发换层，等其他层任务都完事  自动换层部分代码 进行换层逻辑设计

                    //if (allUseFullVehicle.Count == 0)
                    //{
                    //    //var updateRemark = "本层没有可用的车，请等待";
                    //    //if (!string.Equals(updateRemark, task.remark))
                    //    //{
                    //    //    task.remark = updateRemark;
                    //    //    await irmstaskRepository.UpdateAsyncRemark(task);
                    //    //}

                    //    return;
                    //}
                    if (allUseFullVehicle?.Any()==false)
                    {
                        return;
                    }
                    //if (allUseFullVehicle?.Any() ?? false != true) return;

                    #endregion

                    #region 新增  换层预约锁的车不能被选 Update KUn 3.0
           
                    var lockedVehicleIds = (await rmsChangeLayer.selectChangerLayerLocked())
                                            .Select(item => item.VehicleNumberID)
                                            .ToHashSet();
                    if (lockedVehicleIds.ToList().Count() > 0)
                    {
                        foreach (var itemL in lockedVehicleIds.ToList())
                        {

                            var IOControlMessage = await interfaceService.SyncOutput("WMS", "ChangeLayer", null, null, itemL);
                            if (IOControlMessage != null && Convert.ToInt32(IOControlMessage) == 0)
                            {
                                await rmsChangeLayer.UpdateVehicleLocked(itemL, 0, 0);
                                //return;
                            }
                        }
                    }
                    allUseFullVehicle.RemoveAll(vehicle => lockedVehicleIds.Contains(vehicle.rms_id));
                    #endregion

                    #region  3.如果未分车的任务数大于车数，则考虑限制流量（限制入库的）2.0 Update KUn OK

                    #region 注释
                    // var waitRmsTaskCount =  (await irmstaskRepository.GetDevices()).AsQueryable().Where(a => a.Rms_Id != 0).Count();
                    //获取所有的设备信息
                    //var tempWaitRmsTaskCount =  await irmstaskRepository.GetDevices();
                    ////获取RMS任务当前行的数量
                    //var waitRmsTaskCount =  tempWaitRmsTaskCount.AsQueryable().Where(a=>a.Rms_Id !=0).Count();
                    //var waitRmsTaskCount = (await irmstaskRepository.GetAllNotBusyTasK()).Count();
                    #endregion

                    //找出当前层已经分车的任务数 
                    //allUseFullVehicle 当前层可用车数
                    //waitRmsTaskCount 当前层已经分车的任务数
                    var waitRmsTask = await irmstaskRepository.GetAllBusyTasK(startLayer);
                    var waitRmsTaskCount = waitRmsTask.Count();
                    if (waitRmsTaskCount > allUseFullVehicle.Count)
                    {
                        #region  1.限制一层入库车数 (当有出库任务存在的时候,留一半车做出库，均衡下) Update KUn  2.0
                        if (task.task_kind == 1)
                        {
                            //先判断当前层有么有出库任务  
                            //1.有出库任务   
                            //2.取出当前层对应入库任务数量 
                            //3.判断入库任务数大于规定上限 不进行选车

                            var OutBoundTasks = await irmstaskRepository.AllInboundTaskThroughLayers(task.End_Z, 2);
                            if (OutBoundTasks?.Any() == true)
                            {
                                var InTasksCounts = waitRmsTask.AsQueryable().Where(a => a.Rms_Id != 0 && a.task_kind == 1 && a.End_Z == startLayer).Count();

                                if (InTasksCounts > 0)
                                {
                                    var rukuRmsCountSetting = com.GetDictValue("每层入库口最大车辆数");
                                    double maxCount = double.TryParse(rukuRmsCountSetting, out var count) && count > 0.0 ? count : 0.0;
                                    //当前层所有的车数
                                    var toalVehicles = _rmsVehiclesRep.Where(a => a.current_layer == startLayer && a.auto == 1 && a.hand_status == 1 && a.batteing == 0).Count();
                                    if (toalVehicles != 0 && toalVehicles != 1)
                                    {
                                        //var InPercentValue = Math.Truncate(InTasksCounts * 100.0d / toalVehicles * 10) / 10;
                                        //var InPercentValue = Math.Truncate(InTasksCounts * 1.0d  / toalVehicles ) ;
                                        var InPercentValue = InTasksCounts * 1.0d  / toalVehicles  ;
                                        if (InPercentValue > maxCount)
                                        {
                                            var remarkUpdate = ",车辆紧张-入库任务的车辆已有:" + InTasksCounts.ToString() + "个";
                                            //if (!string.Equals(task.remark, remarkUpdate))
                                            //{
                                            //    task.remark = remarkUpdate;
                                            //    //封装的修改方法
                                            //    await irmstaskRepository.UpdateAsyncRemark(task);
                                            //}
                                            string cheackReamrk = "当前层入库车辆占用过多，请稍后!";
                                            if (!string.Equals(task.remark, cheackReamrk))
                                            {
                                                await commandBus.Execute(new UpdateRMSTaskClueCommand
                                                {
                                                    clueLog = $"任务号{task.Task_no}{remarkUpdate}",
                                                    clue = "当前层入库车辆占用过多，请稍后!",
                                                    task = task
                                                });
                                            }
                                            
                                            return;
                                        }
                                    }
                                }


                                #region 1.0版本注释
                                //延迟加载写法  实际只需要加载一次  没给做到后台线程里面
                                //if (string.IsNullOrEmpty(com.rukuConveyorCellCode))
                                //{
                                //    await com.InitConnectRmsServer(serviceProvider);
                                //}
                                //else
                                //{
                                //    if (com.rukuConveyorCellCode.Contains(task.Start_cell))
                                //    {
                                //        //Rms_Id 是车号   就是已经分车了的 并且是当前起点的
                                //        //  var alreadHaveRmsRukuTaskCount = (await irmstaskRepository.GetDevices()).AsQueryable().Where(a => a.Rms_Id != 0 && com.rukuConveyorCellCode.Contains(a.Start_cell)).Count();
                                //        //var alreadHaveRmsRukuTaskCount = (await irmstaskRepository.GetAllBusyTasK(startLayer)).AsQueryable().Where(a => com.rukuConveyorCellCode.Contains(a.Start_cell)).Count();




                                //        var alreadHaveRmsRukuTaskCount = waitRmsTask.AsQueryable().Where(a => com.rukuConveyorCellCode.Contains(a.Start_cell)).Count();

                                //        var rukuRmsCountSetting = com.GetDictValue("每层入库口最大车辆数");
                                //        int maxCount = int.TryParse(rukuRmsCountSetting, out var count) && count > 0 ? count : 2;
                                //        if (alreadHaveRmsRukuTaskCount >= maxCount)
                                //        {
                                //            var remarkUpdate = "任务繁忙-入库任务的车辆已有:" + rukuRmsCountSetting + "个";
                                //            if (!string.Equals(task.remark, remarkUpdate))
                                //            {
                                //                task.remark = remarkUpdate;
                                //                //封装的修改方法
                                //                await irmstaskRepository.UpdateAsyncRemark(task);
                                //            }
                                //            return;
                                //        }
                                //    }
                                //}
                                #endregion
                            }
                        }
                        #endregion

                        //回库任务的限制（不限制）

                        //出库任务的限制（不限制）
                    }
                    #endregion

                    #region 4.同组货位，执行顺序的判断   做个顺序判断 Update KUn 2.0 OK
                    var checkRe = await com.SelectCheckCurRmsTaskABBARmsTask(task, serviceProvider);
                    if (string.IsNullOrEmpty(checkRe) == false)
                    {
                        if (!string.Equals(task.remark, checkRe))
                        {

                            //同一个Scope  管理   规避死锁
                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                            {
                                clueLog = $"任务号{task.Task_no}{checkRe}",
                                clue = checkRe,
                                task = task
                            });

                            //旧代码
                            //task.remark = checkRe;
                            //await irmstaskRepository.UpdateAsyncRemark(task);
                        }
                        return;
                    }
                    #endregion

                    #region   1.判断起点和终点可行，才能选车    出库任务判断 Update KUn 2.0  OK
                    //if (task.Start_Device == 1801 || task.Start_Device == 1802 || task.Start_Device == 1803 || task.Start_Device == 1804)
                    //四向车库起点终点都按4位来
                    if (task.Start_Device / 100 == 18)
                    {
                        //不允许跨层载货
                        if (startLayer == endLayer)
                        {
                            #region 调用A*算法
                            //利用起点货位 编码  kkk 找出当前行货位所有信息
                            var startCell = com.GetCellFromZXY(task.Start_cell);
                            //利用终点货位 编码 kkkk 找出当前货位的所有信息
                            var endCell = com.GetCellFromZXY(task.End_Cell);

                            #region     解析车起点终点    OK

                            if (startCell == null)
                            {
                                task.remark = "起点坐标无法解析，无法选车。" + task.Start_cell;
                                if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                {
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
                                    #region 注释
                                    //task.remark = UpdateRemark;
                                    //if (task.Error_SplitStatus < com.RmsTaskSplitError)
                                    //{
                                    //    //任务异常
                                    //    //task.Error_SplitStatus = com.RmsTaskSplitError;
                                    //task.status = com.RmsTaskSplitError;
                                    //await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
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
                                        clueLog = $"任务号{task.Task_no}{UpdateRemark}",
                                        clue = UpdateRemark,
                                        ErrorSplitStatus = ErrorStatus,
                                        task = task
                                    });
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
                            #region  调用A*算法,先生成一个地图，包括所有货位和道路  先把当前层的地图搞出来  延迟加载着  OK
                            // AStar astart = App.GetRequiredService<AStar>();
                            //这里从货位表中获取节点属性，必须过滤层，只获取当前层的节点   
                            // var allNode = (await cellCommonRepository.GetCell()).AsQueryable().Where(a => a.f_z == startLayer).ToList();
                            //
                            var allNode = await cellCommonRepository.GetAllCurCell(startLayer);
                            #endregion
                            Dictionary<string, int> selectLocker = com.GetDictValue("选车拥堵感知开关") != "0" ? await pLogicAlgorithm.getCoefficient(startLayer)
                                : null;
                            //遍历所有可用的车  单词写的不对 凑合用！
                            foreach (var rms in allUseFullVehicle)
                            {
                              

                                #region   如果车坐标和起点坐标相同 则直接选车 OK 
                                if (rms.current_cell == task.Start_cell)
                                {
                                    smalllength = 0;
                                    selectRms = rms;
                                    break;
                                }
                                #endregion

                                #region   精简逻辑为选最近得车  ook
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
                                //Dictionary<string, int> locker = null;
                                var routeKeyNodes = astart.GetUsefulRouteNode(rms.current_cell, task.Start_cell, true, selectLocker, out int allCount);

                                //没取出当前车的点  就是当前车无法到达  回溯节点是0 也就是车不行
                                if (routeKeyNodes == null || allCount <= 0)
                                {
                                    continue;
                                }

                                //权重瞎乱写的 kkkk  
                                //所有回溯节点数量  + 返回直线段拐点 * 4系数
                                var routeRealDistance = allCount + routeKeyNodes.Count * 3;     //路径真实距离=所有节点数+拐点数*权重，权重=4
                                #endregion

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

                    #region    回库的任务，如果有出库任务的指令，则暂时不选车，除非超时   当前层有出库任务   出库优先 入库不超时不执行逻辑 OOK
                    //设计思路 1.当前层的入库任务不进行 非终点等待区域外车辆的选车
                    //2.会在出库任务完成的时候做关联选车逻辑   硬关联
                    //出库任务有2个以上的



                    //先判断当前任是入库任务 切当前层有出库任务  业主观感不好 注释了
                    //if (task.task_kind == 1)
                    //{
                        //获取出当前层的所有出库任务
                        //var outTaskCount = await irmstaskRepository.SelectTaskCountByLayer(endLayer);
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

                    //}


                    #endregion

                    #region 如果起点货位组有车，且选到的车不是这台车，则不分车  逻辑判断  (判断货位组是几台车) OOK

                    if (selectRms == null)
                    {
                        return;
                    }

                    if (selectRms != null)
                    {
                        //如果是货位，将同组货位都考虑，否则，只考虑要检查的位置
                        //取出车表
                        var allRmsVehical = await rmsvehiclesRepository.GetRMSVehicleList();

                        //返回起点货位的行  老咕噜棒子
                        //var startcell = await cellCommonRepository.GetCellFromZXY(task.Start_cell);

                        //返回所有行的基础属性信息 操作内存 Update KUn 2.0
                        var startcell = com.GetCellFromZXY(task.Start_cell);

                        string checkCellCode = startcell.cell_code;

                        #region  起点货位组拼接 OK
                        //if (startcell.cell_type == 1)
                        //{
                        //    if (startcell != null && startcell.cell_type == 1 && com?.allCell != null)
                        //    {
                        //        //返回同组货位组的所有货位
                        //        var sameGroupCells = com.allCell.Where(a => a.group_cell == startcell.group_cell && a.cell_code != startcell.cell_code).Select(a => a.cell_code).Distinct();

                        //        foreach (var c in sameGroupCells)
                        //        {
                        //            checkCellCode += ";" + c;
                        //        }
                        //    }
                        //}
                        #endregion

                        #region   起点货位组拼接 OK
                        //Update KUn 2.0 性能好的版本
                        if (startcell is { cell_type: 1, group_cell: not null, cell_code: not null } && com?.allCell != null)
                        {
                            var (group, code) = (startcell.group_cell, startcell.cell_code);
                            var codes = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var c in com.allCell)
                            {
                                if (c.group_cell == group && c.cell_code != code && !string.IsNullOrEmpty(c.cell_code))
                                {
                                    codes.Add(c.cell_code);
                                }
                            }
                            if (codes.Count > 0)
                            {
                                var sb = new StringBuilder(codes.Count * 11);
                                foreach (var c in codes)
                                {
                                    sb.Append(';').Append(c);
                                }
                                checkCellCode += sb.ToString();
                            }
                        }
                        #endregion

                        //当前货位组中除了选中车的其他所有车
                        //车不多   车多可以考虑并行查询
                        var _startCellHaveOtherRms = allRmsVehical.Where(a => checkCellCode.Contains(a.current_cell) && a.rms_id != selectRms.rms_id).ToList();

                        if (_startCellHaveOtherRms != null && _startCellHaveOtherRms.Count > 0)
                        {
                            foreach (var startCellHaveOtherRms in _startCellHaveOtherRms)
                            {
                                #region    日志提示信息  OK

                                //var updateRemark = "起点货位组有无法被选择的车辆，车号：" + startCellHaveOtherRms.rms_name + ",等待该车辆避让或离开。" + "检查的位置：" + checkCellCode;

                                //if (!string.Equals(task.remark, updateRemark))
                                //{

                                //    await commandBus.Execute(new UpdateRMSTaskClueCommand
                                //    {
                                //        clueLog = $"任务号{task.Task_no}{updateRemark}",
                                //        clue = updateRemark,
                                //        task = task
                                //    });

                                //    //老咕噜棒子
                                //    //task.remark = updateRemark;
                                //    //await irmstaskRepository.UpdateAsyncRemark(task);
                                //}

                                #endregion

                                #region 如果这台车任务无法执行，则取消这台车的任务  1.当前货位组有车  

                                try
                                {
                                    #region   取消当前通道选车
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
                                        //if (startCellRmsTasks[0].status <= 3 && (startCellRmsTasks[0].Error_SplitStatus > 200 && startCellRmsTasks[0].Error_SplitStatus < 210))
                                        if (startCellRmsTasks is { Count: > 0 } tasks && tasks[0] is { status: < 2, Error_SplitStatus: > 200 and < 210 })
                                        {

                                            //var startCellRmsInstrsCount = (await rmsInstructionsRepository.GetRMSInstructionsByVehicalNo(startCellHaveOtherRms.rms_id)).Count();
                                            var startCellRmsInstrsCount = await rmsInstructionsRepository.GetRMSInstructionTaskCounto(startCellHaveOtherRms.rms_id);

                                            //小任务数为0   小任务因为异常被删除了
                                            if (startCellRmsInstrsCount == 0)
                                            {
                                                var returnResult = irmstaskRepository.updateRmsStatus(startCellRmsTasks[0], 600, 0);

                                                //string Message = "无法选车,更新600处理，起点货位有车" + startCellHaveOtherRms.rms_name + "，且该车辆的任务无法执行" + startCellRmsTasks[0].pallet_barcode;
                                                //logger.LogInformation(1, "常规日志：变更车辆" + Message.ToString());
                                                logger.LogInformation(1, $"选车同通道变更：变更车辆无法选车,更新600处理，起点货位有车{startCellHaveOtherRms.rms_name}，且该车辆的任务无法执行{startCellRmsTasks[0].pallet_barcode}");
                                                return;
                                            }
                                        }
                                    }
                                    #endregion
                                }
                                catch (Exception ex)
                                {
                                    //返回当前线程正在执行的方法
                                    //string TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
                                    //string Message = ex.Message + ex.StackTrace;
                                    //logger.LogInformation(2, "异常日志RmsTaskScHandler:" + Message.ToString() + "");
                                    logger.LogError(2, ex, "异常日志RmsTaskScHandler:{TraceId} | {ExceptionInfo}", "DealTaskWithStatus_SelectRms", ex is null ? "空异常" : $"{ex.Message}\n{ex.StackTrace}");
                                }
                                #endregion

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
                            #region  当前选中的车在充电  发送结束充电标识 OOK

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
                            #endregion

                            // string RequestParam = "****"+palletizeDemoliteFullTime.ElapsedMilliseconds.ToString() + "毫秒#";
                            logger.LogInformation(1, "RMSSelectTask****" + "****" + task.pallet_barcode + "起点：" + task.Start_cell + "-终点：" + task.End_Cell + "。选车：" + selectRms.rms_name + "#" + selectRms.current_cell);
                        }
                        else
                        {
                            var upRemark = "无合适四向车，请等待。";
                            if (!string.Equals(task.remark, upRemark))
                            {
                                await commandBus.Execute(new UpdateRMSTaskClueCommand
                                {
                                    clueLog = $"任务号{task.Task_no}{upRemark}",
                                    clue = upRemark,
                                    task = task
                                });

                                //task.remark = upRemark;
                                //_ = await irmstaskRepository.UpdateAsyncRemark(task);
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
                    var updateRemark = "无空闲四向车，任务等待!";

                    #region 老咕噜棒子
                    //if (!string.Equals(task.remark, updateRemark))//!task.remark.Equals(updateRemark)
                    //{
                    //    task.remark = updateRemark;
                    //    _ = await irmstaskRepository.UpdateAsyncRemark(task);
                    //}
                    #endregion

                    await commandBus.Execute(new UpdateRMSTaskClueCommand
                    {
                        clueLog = $"任务号{task.Task_no}{updateRemark}",
                        clue = updateRemark,
                        task = task
                    });
                }

                #endregion

                logger.LogInformation(1, "DealTaskWithStatus_SelectRms2***方法结束****" + task.Task_no.ToString());
            }
            catch (Exception ex)
            {
                logger.LogInformation(1, "DealTaskWithStatus_SelectRms***方法异常****" + task.Task_no.ToString() + "***异常原因***" + ex);
                throw new Exception("DealTaskWithStatus_SelectRms", ex);
            }
            //_globalSelectRms.Release();
        }

    }
}
