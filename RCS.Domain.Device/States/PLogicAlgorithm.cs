using Google.Protobuf.Compiler;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Mysqlx.Crud;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 四向车对应逻辑封装的 具体逻辑的算法
    /// </summary>
    public class PLogicAlgorithm
        (
        ICommandBus commandBus,
        IServiceProvider serviceProvider,
        ILogger<PLogicAlgorithm> _logger,
        CommonOption commonOption,
        IRMSTaskRepository irmstaskRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        ICellCommonRepository cellCommonRepository,
        IRmsInstructionsRepository irmInstructionsRepository,
        IDictDataRepRepository dictDataRepRepository,
        AStar astart,
        CGetInfo cGetInfo,
        CheckABBA checkABBA,
        IRmsInstructionsRepository rmsInstructionsRepository
        )
    {
        
     //   private readonly ILogger<CommonOption> _logger;
     //   private readonly ILogger<CommonOption> _logger;
        //逻辑有货
        public  int LJ_YOUHUO = 1;
        //逻辑无货
        public  int LJ_WUHUO = 2;
        //共给基础类
       // public CommonOption commonOption;
      // public AStarAlgorithmMapp aStarAlgorithmMapp;
      //  public IRMSTaskRepository irmstaskRepository;
     //   public IRmsvehiclesRepository rmsvehiclesRepository;
     //   public ICellCommonRepository cellCommonRepository;
     //   public IRmsInstructionsRepository irmInstructionsRepository;
      //  public IDictDataRepRepository dictDataRepRepository;
        //拼音上阵 怎么low怎么来
        public  string rukuConveyorCellCode = string.Empty;
        public  string huikuConveyorCellCode = string.Empty;
        public  string chukuConveyorCellCode = string.Empty;
        public string rukuAreaCellCode1 = string.Empty;
        public string rukuAreaCellCode2 = string.Empty;
        public string rukuAreaCellCode3 = string.Empty;
        public string rukuAreaCellCode4 = string.Empty;

       // public  List<WCSCELL> allCell = new List<WCSCELL>();
       // public  List<WCSCELL> allCell = new List<WCSCELL>();
        //public PLogicAlgorithm(ILogger<CommonOption> logger) 
        //{
        //    _logger = logger;
        //}


        /// <summary>
        /// 可以生成避让移动指令（四向车寻路算法）(所有的车和被锁定的货位都处于不可通行的状态,有货的也不可通行)
        /// 没写完 用来左车死锁部分避让的逻辑
        /// 用的元组的方法
        /// </summary>
        /// <param name="task">四向车任务</param>
        /// <param name="startCellCode">指令的起点货位，不是任务的起点,一般是四向车的当前坐标</param>
        /// <param name="endCellCode">指令的终点货位，不是任务的起点，一般是四向车前往的目标地址坐标</param>
        public Task<(bool success,int allNodeCount, string errMessage)> AStarMoveInstrOfBrCanGotoAsync(Rms_vehicles rms, string startCellCode, string endCellCode)
        {
            //try
            //{
           return Task.FromResult<(bool success, int allNodeCount, string errMessage)>((false,1,"2"));
            //    string err = string.Empty;
            //    //返回的错误信息  做当前方法的返回值
            //    string errMessage = string.Empty;
            //    int allNodeCount = 0;
            //    bool result = false;

            //    #region  校验 起点 终点坐标在货位表中有无  校验层
            //    //取出当前货位编码的息  在货位表中有没有
            //    var start = await cellCommonRepository.GetCellFromZXY(startCellCode);
            //    if (start == null)
            //    {
            //        errMessage = "起点坐标不正确，无法寻找路径。";
            //        return (false, allNodeCount, errMessage);
            //    }

            //    //取出终点货位编码信息 在货位表中有没有
            //    var end = await cellCommonRepository.GetCellFromZXY(endCellCode);
            //    if (end == null)
            //    {
            //        errMessage = "终点坐标不正确，无法寻找路径。";
            //        return (false, allNodeCount, errMessage);
            //    }


            //    // 在小车这层是叫做不同层
            //    //起点位置 对应的层
            //    int startLayer = Convert.ToInt32(startCellCode.Substring(0, 2));
            //    //终点位置 对应的层
            //    int endLayer = Convert.ToInt32(endCellCode.Substring(0, 2));

            //    if (startLayer != endLayer)
            //    {
            //        errMessage = "小车当前坐标和目标货位不在同一层，无法生成移动路径。";

            //        return (false, allNodeCount, errMessage);
            //    }
            //    #endregion

            //    #region 调用A*算法

            //    var _cellRep = await cellCommonRepository.GetCell();
            //    //这里从货位表中获取节点属性，必须过滤层，只获取当前层的节点
            //    //取出当前层的所有节点信息
            //    var allNode = _cellRep.AsQueryable().Where(a => a.f_z == startLayer).ToList();


            //    #region 把其他车和被其他车锁定的货位当成立柱，再次计算
            //    //算地图   1.要把其他车 和被其他车锁定的货位当立柱 时时在算一次
            //    var _rmsVehiclesRep = await rmsvehiclesRepository.GetRMSVehicleList();
            //    //取出车表里除了当前车的其他车的所有信息
            //    var allOtherRms = _rmsVehiclesRep.AsQueryable().Where(a => a.rms_name != rms.rms_name.ToString()).ToList();
            //    //取出被车占用的货位
            //    var allSelectCell = _cellRep.AsQueryable().Where(a => a.run_status_rms != 0 ).ToList();
            //    foreach (var otherRms in allOtherRms)
            //    {
            //        var ce = allNode.Where(a => a.cell_code == otherRms.current_cell).FirstOrDefault();
            //        if (ce != null)
            //        {
            //            //ms.SetMappNodeState(Convert.ToInt32(ce.FX), Convert.ToInt32(ce.FY), MapCellState.Wall);
            //        }
            //    }
            //    #endregion


            //    //重新获取起点和终点节点

            //    var emptyCar = false;
            //    astart.MakeMappNodeState(allNode, startCellCode, endCellCode, emptyCar);
            //    astart.MakeMappNodeEdge(allNode, startCellCode, endCellCode, emptyCar);
            //    //根据已经设置好的地图ms，生成AStarNode
            //    astart.GeneralNodeListAndEdge();
            //    var routeKeyNodes = astart.GetUsefulRouteNode(startCellCode, endCellCode, out int allCount);

            //    allNodeCount = allCount;
            //    #endregion

            //    if (routeKeyNodes == null)
            //    {
            //        errMessage = "没有路径，请检查";
            //        return false;
            //    }

            //    result = true;

            //    errMessage = string.Empty;
            //    return result;
            //}
            //catch (Exception ex)
            //{
            //    StackTrace st = new();
            //    _sysLogExRep.CopyNew().Insert(new SysLogEx()
            //    {
            //        TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName,
            //        Message = ex.Message + ex.StackTrace
            //    });
            //    errMessage = ex.Message + ex.StackTrace;
            //    allNodeCount = 0;
            //    return false;
            //}

        }

        /// <summary>
        /// 取LockedCell 算系数用的
        /// </summary>
        /// <returns></returns>
        public async Task<Dictionary<string, int>> getCoefficient(int intLayer,bool select = false)
        {
            #region 旧代码
            //取出所有小任务 有 locked_cell 值不为空的 所有任务 当前层的
            //var allInstructionLockedTask  = await irmInstructionsRepository.GetInstructionsListByLockedCell(intLayer);
            // //遍历lockedCell的  创建个字典 键是当前遍历的 CellCode  值是CellCode出现一次加1
            // Dictionary<string, int> locked = new Dictionary<string, int>();
            // if (allInstructionLockedTask  != null && allInstructionLockedTask.Count()>0)
            // {
            //     foreach (var instruction in allInstructionLockedTask)
            //     {
            //         //var lockedValue =instruction.locked_cell.Split(';') .Where(s => !string.IsNullOrEmpty(s)).ToArray();
            //         var lockedValue =instruction.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries).ToArray();
            //        // var lockedValue = instruction.locked_cell.Split(';');
            //         foreach (var item in lockedValue)
            //         {
            //             if (!locked.ContainsKey(item))
            //             {
            //                 //原来是0 Update kUn 4.0
            //                 locked.Add(item, 1);
            //             }
            //             else
            //             {
            //                 locked.TryGetValue(item, out int value);
            //                 locked[item] = value+1;
            //             }
            //         }
            //     }
            // }
            #endregion

            var allInstructionLockedTask = await irmInstructionsRepository.GetInstructionsListByLockedCell(intLayer);

            Dictionary<string, int> locked = new();

            if (allInstructionLockedTask?.Any() == true)
            {
                foreach (var instruction in allInstructionLockedTask)
                {
                    var willlocked = instruction.locked_cell;

                    //willlocked = "01-16-17;01-16-18;01-16-19;01-16-20;01-16-21;01-16-22;02-06-18;02-06-19;02-06-20;02-06-21;02-06-22;03-16-17;03-16-18;03-16-19;03-16-20;03-16-21;03-16-22";

                    //var lockedCells = instruction.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries);
                    //Update KUn 4.0
                    if (instruction.Cache_locked_cell !=null && !string.Equals("-", instruction.Cache_locked_cell))
                    {
                        willlocked += instruction.Cache_locked_cell;
                    }

                    var lockedCells = willlocked.Split(';', StringSplitOptions.RemoveEmptyEntries);

                  
                    foreach (var cell in lockedCells)
                    {
                        var safetyDoor = commonOption.GetDictValue("安全门站台");
                      
                        //空车都去绕远  
                        if (select)
                        {
                            var safetyDoorEx = commonOption.GetDictValue("空车权重增加");
                            if (safetyDoorEx.Contains(cell))
                            {
                                locked[cell] = locked.TryGetValue(cell, out int count) ? count + 20 : 10;
                            }
                        }
                        if (safetyDoor.Contains(cell))
                        {
                            locked[cell] = locked.TryGetValue(cell, out int count) ? count + 20 :10;
                        }
                        else
                        {
                            locked[cell] = locked.TryGetValue(cell, out int count) ? count + 1 : 1;
                        }
                          
                    }
                }
            }





            return locked;
        }


        /// <summary>
        /// 空车的寻路算法，如果有多个任务分配了这台车，不能调用此方法，容易出问题（四向车寻路算法）
        /// 1.宽松范围选车
        /// 2.空车地图  和 去除了 非执行中的空车所占的货位   没排除轨道
        /// 3.增加了权重概念  货位  和  轨道  的权重概念   
        /// 4.选最短路径  
        /// 5.如果现场发现有选了走不好的   放开3 的条件  用找最短路径的走
        /// 1.去起点   这算法只能进空车
        /// 2.考虑了拥堵系数  
        /// 3.考虑了过滤空闲车
        /// </summary>
        /// <param name="task">四向车任务</param>
        /// <param name="startCellCode">指令的起点货位，不是任务的起点,一般是四向车的当前坐标</param>
        /// <param name="endCellCode">指令的终点货位，不是任务的起点，一般是四向车前往的目标地址坐标</param>
        public async Task<bool> AStarGenerateMoveInstrOfEmptyCar(RMSTasks task, string startCellCode, string endCellCode, RmsTaskScheduleCommand command)
        {
            try
            {
                #region     1.逻辑无货的才能用当前空车算法生成 空车任务指令
                //2-逻辑无货，1-逻辑有货 
                //判断逻辑有货无货
                ushort luoji =await GetRmsLogicHaveGoods(task);
                if (luoji != LJ_WUHUO)
                {
                    //导航去起点  去取货  身上要有货那就不对 
                    return false;
                }

                #endregion

                #region  4.避让任务带货的不用这个算法 Update KUn 4.0
               // 如果在出库区域，且是避让任务 这个任务不能进行拆分小任务？？
                //空车可以走货位 ，  出库区域一般都是  载货车辆   所以不用这个空车 算法
                //外层有常规的载货 算法 计算路径 不用这个
                var devinfo = cGetInfo.GetDeviceInfo(task.Rms_Id);
                //100 是 避让任务  避让任务 带货的不用这个算法
                if (task.task_kind == 100 && devinfo.SplitByte_0 == 1)
                {
                    if (devinfo.SplitByte_0 == 1)
                    {
                        var UpdateRemark = "应该是空车状态，但是开关上报有货，请检查开关。";
                        if (!string.Equals(task.remark, UpdateRemark))
                        {

                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                            {
                                clueLog = $"任务号{task.Task_no}{UpdateRemark}",
                                clue = UpdateRemark,
                                task = task
                            });

                            //task.remark = UpdateRemark;
                            ////await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
                            //await irmstaskRepository.UpdateAsyncRemark(task);
                        }
                       
                      
                    }
                    return false;


                    #region    取出当前车的时时信息   当前车在集中出库口 划分个区域
                    ////取出当前车的时时信息   当前车在集中出库口 划分个区域
                    //var rms = await rmsvehiclesRepository.GetRmsVehicle(task.Rms_no);
                    //if (rms != null)
                    //{
                    //    //取出当前位置
                    //    // var rmsCell = await cellCommonRepository.GetCellFromZXY(rms.current_cell);
                    //    var rmsCell = commonOption.GetCellFromZXY(rms.current_cell);
                    //    //z-x-y 层-排-列   用载货算法  
                    //    if (rmsCell.f_y >= 19 && rmsCell.f_x < 5 && devinfo.SplitByte_0 == 1)
                    //    {
                    //        return false;
                    //    }
                    //}
                    #endregion
                }
                #endregion

                #region    2.该车 分配的任务只有一个 同时该车避让任务也只有一个  Update KUn 3.0
                //取出任务列表  
                var alltask = await irmstaskRepository.GetDevicesList();


                #region  旧代码
                ////取出任务列表  
                //var alltask = await irmstaskRepository.GetDevicesList();
                ////除了避让任务之外的任务
                //var haveSameRmsTaskCountOneCheck = alltask.Where(a => a.Rms_no == task.Rms_no &&  a.pallet_barcode != task.Rms_no.ToString()).Count();
                //var haveSameRmsTaskCountTwoCheck = alltask.Where(a => a.Rms_Id == task.Rms_Id && a.pallet_barcode != task.Rms_no.ToString()).Count();
                //var haveSameRmsTaskCountThreeCheck = alltask.Where(a => a.pallet_barcode == task.Rms_no.ToString()).Count();

                //if (haveSameRmsTaskCountThreeCheck > 1)
                //{
                //    //判断是不是最小那个不是不让走
                //    var tempTask = alltask.Where(a => a.pallet_barcode == task.Rms_no.ToString()).OrderBy(a=> a.Task_no);
                //    if (tempTask?.Any() ==true)
                //    {
                //        if (tempTask.First().Task_no < task.Task_no)
                //        {
                //            return false;
                //        }
                //    }
                //}

                ////当前车有的任务数 除去避让任务   当前车避让任务数
                //if (haveSameRmsTaskCountOneCheck > 1 || haveSameRmsTaskCountTwoCheck > 1 )
                //{
                //    return false;
                //}
                #endregion

                #region    该车只能有一个任务  Update KUn 3.0
                var rmsNoStr = task.Rms_no.ToString();
                int countOne = 0;
                int countTwo = 0;
                int countThree = 0;
                RMSTasks minTask = null;

                foreach (var item in alltask)
                {
                    bool isMatch = item.pallet_barcode == rmsNoStr;

                    if (isMatch)
                    {
                        countThree++;
                        if (minTask == null || item.Task_no < minTask.Task_no)
                        {
                            minTask = item;
                        }
                    }
                    else
                    {
                        if (item.Rms_no == task.Rms_no) countOne++;
                        if (item.Rms_Id == task.Rms_Id) countTwo++;
                    }
                }



                if (countThree > 1 && minTask?.Task_no < task.Task_no)
                {
                    return false;
                }


                if (countOne > 1 || countTwo > 1)
                {
                    return false;
                }

                #endregion

                #endregion

                #region    3. 预留逻辑目标位置不能走空车会拥堵  特殊点位走空车会堵的 不能有车占用  这个位置的一直处于让开状态
                //if (endCellCode == "01-31-05" /*|| endCell == "01-30-05"*/ )
                //{
                //    return false;
                //}
                #endregion

                //校验的初始化赋值  
                bool result = false;

                #region  5.校验 起点和终点 位置在货位表中有没有   就是 车当前位置  和  取货的起点

                //算起点位置的货位表信息
                var startCell =commonOption.GetCellFromZXY(startCellCode);
                //算终点位置的货位信息
                var endCell = commonOption.GetCellFromZXY(endCellCode);

                //起点 判断
                if (startCell == null)
                {
                    task.remark = "起点坐标不正确，无法寻找路径。" + task.Start_cell;
                    if (task.Error_SplitStatus < commonOption.RmsTaskSplitError)
                    {
                        //任务异常
                        task.Error_SplitStatus = commonOption.RmsTaskSplitError;
                        await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
                    }
                    return false;
                }

                //终点  判断
                if (endCell == null)
                {
                    task.remark = "终点坐标不正确，无法寻找路径。" + task.End_Cell;
                    if (task.Error_SplitStatus < commonOption.RmsTaskSplitError)
                    {
                        //任务异常
                        task.task_level =  commonOption.RmsTaskSplitError;
                        await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
                    }
                 
                    return false;
                }
                #endregion 

                #region 6.校验 当前车 当前位置 和 当前终点位置  是不是同一层  不是同层不能走
                
                int startLayer =task.Start_Z;
                int endLayer = task.End_Z;
                if (startLayer != endLayer)
                {
                    var updateRemark = "小车当前坐标和目标货位不在同一层，无法生成移动路径。";
                    if (task.Error_SplitStatus < commonOption.RmsTaskSplitError)
                    {
                        //任务异常
                        task.Error_SplitStatus = commonOption.RmsTaskSplitError;
                       
                    }
                    if (!string.Equals(task.remark, updateRemark))
                    {
                        task.remark = updateRemark;
                        await irmstaskRepository.UpdateRemarkAndErrorSplit(task);
                    }
                    
                    return result;
                }

                #endregion

                #region   7. 算法生成小任务
                //当前大任务号 对应的小任务
                Rms_instructions rmsInstructions = await  irmInstructionsRepository.GetRMSInstructionsFirst(task);
                // 没有这个指令才去生成，有了就不生成了
                if (rmsInstructions == null)
                {
                    #region  空车去起点避开别的车   不让别的车生成避让任务  空闲的车 运动的车会跑 当前点不准  通过lock能排除

                    #region  注释
                    //取出当前层的所有除了自己其他车的所有位置  排除任务起点终点

                    //if (allOtherRmsLocat != null)
                    //{
                    //    allOtherRmsLocat.RemoveAll(cell => cell == task.Start_cell || cell == task.End_Cell);
                    //}

                    //var cheackCellEnd = commonOption.GetCellFromZXY(task.End_Cell);
                    //var cellgroupEnd = commonOption.GetGroupCellCodeExceptSelf(cheackCellEnd);
                    //var cheackCellStart = commonOption.GetCellFromZXY(task.Start_cell);
                    //var cellgroupStart = commonOption.GetGroupCellCodeExceptSelf(cheackCellStart);
                    //if (allOtherRmsLocat != null)
                    //{
                    //    allOtherRmsLocat.RemoveAll(cell => cell == task.Start_cell || cell == task.End_Cell || cellgroupEnd.Contains(cell) || cellgroupStart.Contains(cell));
                    //}

                    //foreach (var item in allOtherRmsLocat)
                    //{
                    //    var cheackCelltype = commonOption.GetCellFromZXY(item);
                    //    if (cheackCelltype.cell_type == 10)
                    //    {
                    //        allOtherRmsLocat.RemoveAll(cell => cell == cheackCelltype.cell_code);
                    //    }
                    //}
                    #endregion

                    #region  移库终点通道 和 起点通道   和 轨道
                    var allOtherRmsLocat = await rmsvehiclesRepository.GetCurrentCellRmsVehicleExcptSelf(task.Start_Z, task.Rms_no);
                    var endCell2 = commonOption.GetCellFromZXY(task.End_Cell);
                    var startCell2 = commonOption.GetCellFromZXY(task.Start_cell);

                    //allOtherRmsLocat?.RemoveAll(cell =>
                    //    cell == task.Start_cell ||
                    //    cell == task.End_Cell ||
                    //    commonOption.GetGroupCellCodeExceptSelf(endCell2).Contains(cell) ||
                    //    commonOption.GetGroupCellCodeExceptSelf(startCell2).Contains(cell) ||
                    //    commonOption.GetCellFromZXY(cell).cell_type == 10
                    //);

                    allOtherRmsLocat?.RemoveAll(cell =>
                         cell == task.Start_cell ||
                         cell == task.End_Cell ||
                         commonOption.GetGroupCellCodeExceptSelf(endCell2)?.Contains(cell) == true ||
                         commonOption.GetGroupCellCodeExceptSelf(startCell2)?.Contains(cell) == true ||
                         commonOption.GetCellFromZXY(cell)?.cell_type == 10
                         );



                    #endregion


                    #endregion

                    #region 调用A*算法
                    //算法优化
                    //增加拥堵系数概念   拥堵系数从
                    //这里从货位表中获取节点属性，必须过滤层，只获取当前层的节点
                    //空车 设置地图的状态 方向 X Y
                    //特殊地图  去除有车的货位
                    //增加权重概念   通过所有 locked_cell 
                    //优化地图 去除当前车占用的位置  只去掉货位  不去掉主轨
                    ////取出当前层所有的节点
                    ///




                    var allNode =  await cellCommonRepository.GetAllCurCell(startLayer);
                    //空车算法
                    var emptyCar = true;

                    List<WCSCELL> noRmsCell = new List<WCSCELL>();
                    if (allOtherRmsLocat != null)
                    {
                        noRmsCell = allNode.Where(a => allOtherRmsLocat.Contains(a.cell_code)).ToList();
                    }

                    ////当是避让其他车任务的时候  需要移除避让车当前所在点位 Update KUn 4.0 待测试
                    /////后工序特殊
                    if (task.task_kind == 100 && task.origin_pallet_barcode != null && task.origin_pallet_barcode.Length > 4 && emptyCar)
                    {
                        var OavoidTask = await irmstaskRepository.SelecTaskByPalletBarcode(task.origin_pallet_barcode);
                        if (OavoidTask != null && OavoidTask .Count>0&& OavoidTask.FirstOrDefault()?.Rms_no != 0 && OavoidTask.FirstOrDefault()?.Rms_Id != 1000)
                        {
                            int intVehicel = OavoidTask.FirstOrDefault().Rms_no;
                            var oCurrentVehicle = await rmsvehiclesRepository.GetRmsVehicle(intVehicel);
                            if (oCurrentVehicle is { } && oCurrentVehicle.current_layer == startLayer)
                            {
                                var OCell = commonOption.GetCellFromZXY(oCurrentVehicle.current_cell);
                                noRmsCell.Add(OCell);
                            }

                        }
                    }


                    //启用移除特殊点 
                    await astart.MakeMappNodeState(allNode, startCellCode, endCellCode, emptyCar, noRmsCell,true);
                    //制作节点的边方向
                    await astart.MakeMappNodeEdge(allNode, startCellCode, endCellCode, emptyCar);
                    //算出地图中所有点的拥堵系数 
                    //根据已经设置好的地图ms，生成AStarNode
                    astart.GeneralNodeListAndEdge();
                    //返回的是 合并好拐点的  并且是剔除起点和终点通道
                    //空车算法考虑拥堵系数
                    Dictionary<string, int> locker= await getCoefficient(startLayer,emptyCar);
                    //if (task.task_kind == 100 && task.origin_pallet_barcode.Length>4 && emptyCar)
                    //{
                    //    locker = null;
                    //}

                    #region 新增避让车权重 Update KUn 4.0
                    //新增避让车点位权重  不到效果怎么样 测试下 task.task_kind == 100 &&
                    if ( emptyCar)
                    {
                        //查出所有车的位置  
                       var lockeCar  =  await   rmsvehiclesRepository.GetCurrentLayerRmsVehicle(startLayer);
                        foreach (var vehicle in lockeCar)
                        {
                            if (vehicle.rms_id ==1027)
                            {

                            }
                            if (vehicle.rms_id == task.Rms_no)
                            {
                                continue;
                            }
                            var vehicleMove = cGetInfo.GetDeviceInfo(vehicle.rms_id);
                            if (vehicleMove.MotionStatus ==0)
                            {
                                var vehicleCurrentCell = vehicle.current_cell;
                                locker[vehicleCurrentCell] = locker.TryGetValue(vehicleCurrentCell, out int count) ? count + 100 : 100;
                            }
                            
                        }
                    }
                    #endregion






                    #region  特殊部分 出库口区域 避让任务 优先走路 LJ3 后工序  
                    //&& Convert.ToInt32(startCellCode.Substring(6, 2)) <= 18 && Convert.ToInt32(startCellCode.Substring(6, 2)) >=21
                    //if (task.task_kind == 100 && Convert.ToInt32(startCellCode.Substring(3, 2)) <= 6)
                    //{
                    //    emptyCar = false;
                    //}

                    #endregion

                    //emptyCar = false;
                    var routeKeyNodes = astart.GetUsefulRouteNode(startCellCode, endCellCode, emptyCar, locker, out int allCount);


                    #endregion

                    if (routeKeyNodes == null)
                    {
                        var UpdateReamrk = "空车算法没有路径，请等待!";
                        if (!string.Equals(task.remark, UpdateReamrk))
                        {
                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                            {
                                clueLog = $"任务号{task.Task_no}{UpdateReamrk}",
                                clue = UpdateReamrk,
                                task = task
                            });

                            //task.remark = UpdateReamrk;
                            //await irmstaskRepository.UpdateAsyncRemark(task);
                        }
                     
                        return false;
                    }
                    //_logger.LogInformation(1,$"空车选点更新的点位内容****{routeKeyNodes.ToString()}****对应使用的车emptyCar***{emptyCar}****任务号****{task.Task_no}****条码****{task.pallet_barcode}****避让条码***{task.origin_pallet_barcode??"-"}");
                    //入参 1. routeKeyNodes  合并除了起点和终点通道的 其余的所有节点  都是端点    2.层 RMS task 3.四向车编号
                    result =await AStarInsertInstructionAsync(routeKeyNodes, startLayer, task, task.Rms_no.ToString());

                }
                #endregion

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogInformation("AStarGenerateMoveInstrOfEmptyCar****f方法异常****"+ "Message:"+ ex.Message);
                //return false;
                throw new Exception("AStarGenerateMoveInstrOfEmptyCar", ex);
            }

        }



        /// <summary>
        /// 逻辑有货无货逻辑
        /// 1.如果是避让任务  避让任务的条码用原来的条码 用来判断车上是否逻辑有货
        /// Update  KUn 2.0 被动避让  和 主动避让  都是步骤1  空车避让算法
        /// </summary>
        /// <param name="rmsTasks"></param>
        /// <returns></returns>
        public async Task<ushort> GetRmsLogicHaveGoods(RMSTasks rmsTasks)
        {
            //逻辑有货，和逻辑无货 
            ushort luoji = 0;
            //取出任务类型
            //var taskKind = commonOption.GetRmsTaskKind(rmsTasks);
            var taskKind = rmsTasks.task_kind;

            #region  旧版本代码
            //if (taskKind == 100 || taskKind == 90 || taskKind == 99 || rmsTasks.pallet_barcode == rmsTasks.Rms_no.ToString())
            //{
            //    //var _rmsTaskRep = await irmstaskRepository.GetDevices();
            //    //////避让任务 找出避让任务对应的原来任务
            //    //var originTask = _rmsTaskRep.AsQueryable().Where(a => a.pallet_barcode == rmsTasks.origin_pallet_barcode).ToList();

            //    #region  避让任务都会有带货避让和 空车避让步骤  
            //    //var originTask = await irmstaskRepository.GetAvoidtaskOrigin(rmsTasks);
            //    //if (originTask.Count() > 0)
            //    //{
            //    //    //有关联任务，则按照关联任务的有货无货运行
            //    //    //小于3的  0，1，2   0-任务初始化选择车辆   1，2-小车导航去起点  
            //    //    if (originTask[0].status < 3)
            //    //    {
            //    //        luoji = 2;  //无货
            //    //    }
            //    //    else if (originTask[0].status == 3)
            //    //    {
            //    //        //小车导航去终点
            //    //        luoji = 1;  //有货
            //    //    }
            //    //    else
            //    //    {
            //    //        luoji = 0;//任务状态异常，无法计算逻辑有货
            //    //    }
            //    //}
            //    //else
            //    //{
            //    //    //正常任务
            //    //    if (rmsTasks.status < 3)
            //    //    {
            //    //        luoji = 2;  //无货
            //    //    }
            //    //    else if (rmsTasks.status == 3)
            //    //    {
            //    //        luoji = 1;  //有货
            //    //    }
            //    //    else
            //    //    {
            //    //        luoji = 0;//任务状态异常，无法计算逻辑有货
            //    //    }
            //    //}
            //    #endregion

            //    //正常任务
            //    if (rmsTasks.status < 3)
            //    {
            //        luoji = 2;  //无货
            //    }
            //    else if (rmsTasks.status == 3)
            //    {
            //        luoji = 1;  //有货
            //    }
            //    else
            //    {
            //        luoji = 0;//任务状态异常，无法计算逻辑有货
            //    }
            //}
            //else //if (taskKind == 0)
            //{
            //    //正常任务
            //    if (rmsTasks.status < 3)
            //    {
            //        luoji = 2;  //无货
            //    }
            //    else if (rmsTasks.status == 3)
            //    {
            //        luoji = 1;  //有货
            //    }
            //    else
            //    {
            //        luoji = 0;//任务状态异常，无法计算逻辑有货
            //    }
            //}
            #endregion
            //99 充电   100 避让 90 充电避让任务 条码等于车号
            luoji = rmsTasks.status switch
            {
                < 3 => 2,   // 无货
                3 => 1,     // 有货
                _ => 0      // 异常
            };

            return luoji;
        }


        //异步lock
        private static readonly SemaphoreSlim semaphore = new SemaphoreSlim(1, 1);

        /// <summary>
        /// GetRmsInstructionNo 方法的线程锁
        /// </summary>
        //private static object _queryInstrNo = new object();
        private static readonly SemaphoreSlim semaphore2 = new SemaphoreSlim(1, 1);

        const int reserveMaxValue = 30000;
        /// <summary>
        /// 获取任务号 RMS对应的小任务号
        /// Kevin 校验过
        /// </summary>
        /// <returns></returns>
        public async Task<int> GetRmsInstructionNoAsync()
        {
            await semaphore2.WaitAsync();

            try
            {
                int newValue = -1;
                var dictData = await dictDataRepRepository.GetDictionaryValue("RMS指令号");
                if (dictData != null)
                {
                    //取出 指令号的值  转换成int类型
                    //1001 的目的是 从车号开始  1000 以下打算留给 小任务号  避让区间用的
                    var re = int.TryParse(dictData, out newValue);
                    if (re == true)
                    {
                        newValue++;
                        if (newValue >= reserveMaxValue)
                        {
                            newValue = 1001;
                        }
                    }
                    else
                    {
                        newValue = 1001;
                    }
                }
                else
                {
                    //插入一条字典
                    newValue = 1001;
                }
                bool boolRepeatedValue;
                do
                {
                    boolRepeatedValue = await IFExitRmsInstructionNo(newValue);
                    if (boolRepeatedValue)
                    {
                        newValue++;
                        // 新增：超过预留区间时重置
                        if (newValue > reserveMaxValue)
                        {
                            newValue = 1001;
                        }
                        else if (newValue >= 29000)  
                        {
                           
                        }
                    }
                } while (boolRepeatedValue);  // 循环直到找到可用值


                #region
                ////不适用await  因为这个想写成同步方法
                //bool boolRepeatedValue = await IFExitRmsInstructionNo(newValue);


                ////判断表是否有重复值
                //if (boolRepeatedValue == true)
                //{
                //    _ = await UpdateRmsInstructionNo(newValue);
                //    newValue = await GetRmsInstructionNoAsync();

                //}
                #endregion


                _ = await UpdateRmsInstructionNo(newValue);
                return newValue;
            }
            catch (Exception ex)
            {
                string Message = ex.Message + "****" + ex.StackTrace;
                _logger.LogInformation("GetRmsInstructionNo()****对应小任务号更新方法异常:" + Message);
                return -1;
            }

            finally
            {
                semaphore2.Release();
            }


        }

        private static readonly SemaphoreSlim semaphoreInstrMin = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 拆分 小任务 进行蠕动的时候 用小于1000一下的小任务进行 大于500
        /// </summary>
        /// <returns></returns>
        public async Task<int> GetRmsInstructionNoMini()
        {
            await semaphoreInstrMin.WaitAsync();
            try
            {
                int newValue = -1;
                //var dictData = commonOption._dictDataRep.AsQueryable().Where(a => a.code == "MiniRMS指令号").FirstOrDefault();
                var dictData = await dictDataRepRepository.GetDictionaryValue("MiniRMS指令号");


                if (dictData != null)
                {
                    //var re = int.TryParse(dictData.value, out newValue);
                    var re = int.TryParse(dictData, out newValue);
                    if (re == true)
                    {
                        newValue++;
                        if (newValue >= 900)
                        {
                            newValue = 500;
                        }
                    }
                    else
                    {
                        newValue = 500;
                    }
                }
                else
                {
                    //插入一条字典
                    newValue = 500;
                }

                //不适用await  因为这个想写成同步方法
                bool boolRepeatedValue =await IFExitRmsInstructionNo(newValue);
                //  bool boolRepeatedValue = ifTask.Result;
                //判断表是否有重复值
                if (boolRepeatedValue == true)
                {
                    await UpdateRmsInstructionNoMini(newValue);
                    newValue =await GetRmsInstructionNoMini();

                }

                await UpdateRmsInstructionNoMini(newValue);
                return newValue;

            }
            catch (Exception ex)
            {
                
                _logger.LogInformation("GetRmsInstructionNoMini**报错：" + ex.Message);
                return -1;
            }

            finally
            {
                semaphoreInstrMin.Release();
            }

        }

        /// <summary>
        /// 安全门任务号小的
        /// </summary>
        /// <returns></returns>
        public async Task<int> GetRmsInstructionSafeMini()
        {
            await semaphoreInstrMin.WaitAsync();
            try
            {
                int newValue = -1;
                //var dictData = commonOption._dictDataRep.AsQueryable().Where(a => a.code == "MiniDoor指令号").FirstOrDefault();
                var dictData = await dictDataRepRepository.GetDictionaryValue("MiniDoor指令号");

                if (dictData != null)
                {
                    //var re = int.TryParse(dictData.value, out newValue);
                    var re = int.TryParse(dictData, out newValue);
                    if (re == true)
                    {
                        newValue++;
                        if (newValue >= 480)
                        {
                            newValue = 1;
                        }
                    }
                    else
                    {
                        newValue = 1;
                    }
                }
                else
                {
                    //插入一条字典
                    newValue = 1;
                }

                bool boolRepeatedValue = await IFExitRmsInstructionNo(newValue);
                //判断表是否有重复值
                if (boolRepeatedValue == true)
                {
                    await UpdateRmsInstructionNoMini(newValue);
                    newValue = await GetRmsInstructionNoMini();

                }

                await UpdateRmsInstructionNoMiniDoor(newValue);
                return newValue;

            }
            catch (Exception ex)
            {

                _logger.LogInformation("GetRmsInstructionNoMini**报错：" + ex.Message);
                return -1;
            }

            finally
            {
                semaphoreInstrMin.Release();
            }
        }
        /// <summary>
        /// 判断rms指令号在队列中是否存在，true已经存在；false不存在
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>
        public async Task <bool> IFExitRmsInstructionNo(int rmsInstructionNo)
        {
            try
            {
              //  var _rmsInstructionsRep = await irmInstructionsRepository.GetRMSInstructionsList();
              //  var count = _rmsInstructionsRep.AsQueryable().Where(a => a.task_no == rmsInstructionNo).Count();
                //判断当前小任务号存在不存在
                var _rmsInstructionsRep = await irmInstructionsRepository.GetInstructionsNo(rmsInstructionNo);
                var count = _rmsInstructionsRep.Count();
                if (count > 0)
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
               string Message = ex.Message + ex.StackTrace;
                _logger.LogInformation("IFExitRmsInstructionNo****判断任务是否存在****:" + Message);
                return false;
            }

            finally
            {

            }
        }

        /// <summary>
        /// UpdateRmsInstructionNo  
        /// 更新小任务号 RMS指令号
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRmsInstructionNo(int rmsInstructionNo)
        {
            try
            {
                var count = await dictDataRepRepository.UpdateAsyncDictDataValueInstructionNo(rmsInstructionNo);
                if (count > 0)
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
               
                _logger.LogInformation("UpdateRmsInstructionNo****更新小任务号****" + ex.Message);
                return false;
            }

        }
        /// <summary>
        /// 
        /// </summary>
        /// <param name="rmsInstructionNo"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRmsInstructionNoMini(int rmsInstructionNo)
        {
            try
            {
                var count = await dictDataRepRepository.UpdateAsyncDictDataValue(rmsInstructionNo);
                if (count > 0)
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
               
                _logger.LogInformation("UpdateRmsInstructionNoMini****小任务号创建****" + ex.Message);
                return false;
            }

        }

        public async Task<bool> UpdateRmsInstructionNoMiniDoor(int rmsInstructionNo)
        {
            try
            {
                var count = await dictDataRepRepository.UpdateAsyncDictDataValueDoor(rmsInstructionNo);
                if (count > 0)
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

                _logger.LogInformation("UpdateRmsInstructionNoMini****安全门小任务号创建****" + ex.Message);
                return false;
            }


        }
        /// <summary>
        /// 空车插入小任务的逻辑     导航去终点   都用的这插入的小任务  这地的命令字发送的时候都需要被更新
        /// 入参 1. routeKeyNodes  合并除了起点和终点通道的 其余的所有节点  都是端点    2.层 RMS task 3.四向车编号
        /// 
        /// 
        /// 1.导航去起点  空车 算法  和 载货算法都进
        /// 
        /// </summary>
        /// <param name="routeKeyNodes"></param>
        /// <param name="startLayer"></param>
        /// <param name="task"></param>
        /// <param name="rms"></param>
        /// <returns></returns>
        public async Task<bool> AStarInsertInstructionAsync(List<Node> routeKeyNodes, int startLayer, RMSTasks task, string rms)
        {

            bool result = false;
            startLayer = Convert.ToInt32(startLayer);
            try
            {
                //线程lock  一次只能生成一条任务
                //await semaphore.WaitAsync();

                #region  判断小任务列表有没有当前任务号的任务  有的话就是已经拆分了的
                //  判断小任务列表中有没有当前任务号的任务
                var instrCount = await irmInstructionsRepository.GetRMSInstructionsByTaskNo(task.Task_no);
                if (instrCount.Count() > 0)
                {
                    return false;
                }
                #endregion

                #region 两个节点一个线段，生成一条移动的指令
                //routeKeyNodes  是回溯回来的  所以是从小到大的
                Node lineStart = null;
                Node lineEnd = null;
                int K = 1;
                int instrNo = 1;
                foreach (var node in routeKeyNodes)
                {
                    if (lineStart == null)
                    {
                        lineStart = node;
                        continue;
                    }
                    if (lineEnd != null)
                    {
                        lineStart = lineEnd;
                    }
                    lineEnd = node;
                    var ccc = commonOption.allCell;
                    int y = lineEnd.Y;
                    int x = lineEnd.X;
                    //起点货位 allCell 用来查固定值 这固定值用内存中的值来查询
                    WCSCELL s1 = commonOption.allCell.Where(a => a.f_z == startLayer && a.f_x == lineStart.X && a.f_y == lineStart.Y).FirstOrDefault();
                    //终点货位
                    WCSCELL e1 = commonOption.allCell.Where(a => a.f_z == startLayer && a.f_x == lineEnd.X && a.f_y == lineEnd.Y).FirstOrDefault();
                    var e2 = commonOption.allCell.Where(a => a.f_z == startLayer && a.f_x == lineEnd.X && a.f_y == lineEnd.Y);
                    var e3= ccc.Where(a => a.f_z == startLayer && a.f_x == x && a.f_y == y).FirstOrDefault();

                    if (s1 != null && e1 != null)
                    {
                        #region  所有要被锁定的货位 （必须有方向，从起点到终点，不能反过来）
                        // 返回选出的当前线段的所有点  每个线段 都多锁定一个点   因为车比货位大  一个车占2个货格
                        //X 是主轨 方向  X 不多锁了 
                        // var allLockNode = GetLineAllNodes(lineStart, lineEnd, true, true);
                        //一点算法
                        var allLockNode = GetLineAllNodes(lineStart, lineEnd, true, true);

                        StringBuilder lockNode = new();
                        int i = 1;

                        #region  Y 起点货位方向多锁定一个起点
                        //多锁定一个起点  只在货位Y方向
                        if (s1.cell_type == 1) // 确保起点是货位类型
                        {
                            // 计算起点外侧的点
                            Node startOuterNode = CalculateStartOuterNode(lineStart, lineEnd); 

                            var outerCell = commonOption.allCell.Where(a => a.f_z == startLayer &&
                                                                          a.f_x == startOuterNode.X &&
                                                                          a.f_y == startOuterNode.Y).FirstOrDefault();

                            if (outerCell != null && outerCell.cell_type == 1 && Math.Abs(s1.f_y - outerCell.f_y) == 1 && outerCell.cell_code != s1.cell_code)
                            {
                                lockNode.Append(";").Append(outerCell.cell_code);
                            }
                        }
                        #endregion

                        //循环遍历每个点
                        foreach (var n in allLockNode)
                        {
                            //排除掉 没有的货位
                            var cell = commonOption.allCell.Where(a => a.f_z == startLayer && a.f_x == n.X && a.f_y == n.Y).FirstOrDefault();
                            if (cell != null)
                            {
                                #region 如果终点是母轨,锁定的货位只到母轨，不多锁定一个  double_fork 是标记是子轨还是母轨 关键
                                //e1 是终点货位   终点是入库口也不多锁 Update KUn 6.0 终点是边界货位也不多锁 ||(e1.group_cell.Contains(cell.cell_code)&& e1.cell_type==1)
                                if ((e1.cell_code == cell.cell_code && e1.cell_type == 10 && cell.double_fork == 0) || (e1.group_cell.Contains(cell.cell_code) && e1.cell_type == 1 && e1.cell_code == cell.cell_code))//|| (e1.cell_code == cell.cell_code && e1.cell_type == 10 && cell.double_fork == 1 && e1.cell_code_wms != null && "12024,12029,22001,22002,32001,32002,12023,12120".Contains(e1.cell_code_wms))
                                {
                                    //把终点加上，结束循环
                                    lockNode.Append(";").Append(cell.cell_code);
                                    break;
                                }
                                #endregion
                        
                                //如果是特殊轨道 是不是需要多锁定个  先按正常写法来
                                lockNode.Append(";").Append(cell.cell_code);
                            }
                            i++;
                        }
                        #endregion

                        #region  插入的小任务 指令

                        //插入指令表 
                        //小任务号  非蠕动模式  不插入低于1000以下的小任务
                         instrNo = await GetRmsInstructionNoAsync();
                       

                        Rms_instructions bean = new();
                        bean.instructions_no = instrNo;                                     //小任务号
                        bean.task_no = task.Task_no;//WCS下发的大任务号
                        bean.task_kind = task.status;//任务类型 去起点的任务  1任务类型是1 （默认写0  
                        bean.instructions_level = Convert.ToInt32(task.task_level); //任务优先级
                        bean.rms_no = Convert.ToInt32(rms);//车辆
                        bean.status = 0; //小任务状态
                        bean.start_cell = s1.cell_code;//起点货位
                        bean.current_cell = "-"; //当前货位
                        bean.end_cell = e1.cell_code;//终点货位

                        //if (task.task_kind == 100&& task.status !=3)
                        //{
                        //    bean.end_cell = s1.cell_code;
                        //}
                        bean.locked_cell = lockNode.ToString();//锁定的所有点
                        bean.device_command_index = 1; //命令字默认插入的是1  后面发送的时候改
                        bean.pallet_barcode = task.pallet_barcode; //托盘条码
                        bean.send_count = 0;
                        bean.create_time = DateTime.Now; //当前任务的创建时间
                        bean.CommandType = task.task_kind;
                        bean.instructions_no_send = K; //记录当前小任务顺序的序号
                        #endregion

                        //更新语句
                        result = await irmInstructionsRepository.AStarInsertInstruction(bean);

                        _logger.LogInformation(1,"AStarInsertInstructionAsync: 生成新小任务****指令号:" + instrNo + "****WCS任务号：" + bean.task_no + "****锁定货位：" + bean.locked_cell + "****任务类型:" + bean.task_kind);
                        K++;
                    }
                    else
                    {
                        var UpdateRemark = "找不到货位，无法生成移动路径。";
                        if (!string.Equals(task.remark, UpdateRemark))
                        {
                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                            {
                                clueLog = $"任务号{task.Task_no}{UpdateRemark}",
                                clue = UpdateRemark,
                                task = task
                            });
                            //task.remark = "找不到货位，无法生成移动路径。";
                            //await irmstaskRepository.UpdateAsyncRemark(task);
                        }
                      
                        return result;
                    }
                }
                if (instrNo >=29000)
                {
                    await dictDataRepRepository.UpdateAsyncDictDataValueInstructionNo(1001); ;
                }
                #endregion
            }
            catch (Exception ex)
            {

                _logger.LogInformation(1, "AStarInsertInstructionAsync****合并节点方法异常****" + ex.Message);
                throw new Exception("AStarInsertInstructionAsync", ex);
            }
            finally
            {
                // 释放信号量，允许其他任务访问
                //semaphore.Release();
            }

            return result;
        }



        private static readonly SemaphoreSlim _globalMoveInstr = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 2.载货算法 Update KUn 3.0 
        /// 生成移动指令（四向车寻路算法）
        ///  把限制条件都拿掉了  宽松寻路
        ///  去终点  载货
        /// 载货算法严格的 但是可以让车让开
        /// </summary>
        /// <param name="task">四向车任务</param>
        /// <param name="startCellCode">指令的起点货位，不是任务的起点,一般是四向车的当前坐标</param>
        /// <param name="endCellCode">指令的终点货位，不是任务的起点，一般是四向车前往的目标地址坐标</param>
        public async Task<bool> AStarGenerateMoveInstr(RMSTasks task, string startCellCode, string endCellCode)
        {
            await  _globalMoveInstr.WaitAsync();
            try
            {
                if (task.Rms_no ==1034)
                {

                }

                if (task ==null)
                {
                    return false;
                }

                bool result = false;

                #region  任务状态 校验  数量校验  可以多个避让任务 但是必须1 个个来   正常任务只能有个 当前车的
                //取出任务列表  
                var alltask = await irmstaskRepository.GetDevicesList();
                if (alltask is not { Count: > 0 })
                {
                    return false;
                }

                //if (alltask == null || !alltask.Any())
                //{
                //    return false;
                //}


                #region  旧版本代码
                //除了避让任务之外的任务
                //该车只能有一个任务
                //var haveSameRmsTaskCountOneCheck = alltask.Where(a => a.Rms_no == task.Rms_no && a.pallet_barcode != task.Rms_no.ToString()).Count();
                //var haveSameRmsTaskCountTwoCheck = alltask.Where(a => a.Rms_Id == task.Rms_Id && a.pallet_barcode != task.Rms_no.ToString()).Count();
                //var haveSameRmsTaskCountThreeCheck = alltask.Where(a => a.pallet_barcode == task.Rms_no.ToString()).Count();

                //if (haveSameRmsTaskCountThreeCheck > 1)
                //{
                //    //判断是不是最小那个不是不让走
                //    var tempTask = alltask.Where(a => a.pallet_barcode == task.Rms_no.ToString()).OrderBy(a => a.Task_no);
                //    if (tempTask?.Any() == true)
                //    {
                //        if (tempTask.First().Task_no < task.Task_no)
                //        {
                //            return false;
                //        }
                //    }
                //}


                ////当前车有的任务数 除去避让任务   当前车避让任务数
                //if (haveSameRmsTaskCountOneCheck > 1 || haveSameRmsTaskCountTwoCheck > 1)
                //{
                //    return false;
                //}


                #endregion

                #region    该车只能有一个任务  Update KUn 3.0
                var rmsNoStr = task.Rms_no.ToString();

                int countOne = 0;
                int countTwo = 0;
                int countThree = 0;
                RMSTasks minTask = null;

                foreach (var item in alltask)
                {
                    bool isMatch = item.pallet_barcode == rmsNoStr;

                    if (isMatch)
                    {
                        countThree++;
                        if (minTask == null || item.Task_no < minTask.Task_no)
                        {
                            minTask = item;
                        }
                    }
                    else  
                    {
                        if (item.Rms_no == task.Rms_no) countOne++;
                        if (item.Rms_Id == task.Rms_Id) countTwo++;
                    }
                }



                //if (countThree > 1 && minTask?.Task_no < task.Task_no)
                //{
                //    return false;
                //}


                if (countOne > 1 || countTwo > 1)
                {
                    return false;
                }

                #endregion


                #endregion

                #region   起点终点校验

                var startCell = commonOption.GetCellFromZXY(startCellCode);
                var endCell = commonOption.GetCellFromZXY(endCellCode);
                //判断当前起点有没有  没有标记在当前任务上
                if (startCell == null)
                {
                    var UpdateReamrk = "起点坐标无法解析，无法寻找路径。";
                    if (!string.Equals(UpdateReamrk, task.remark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{UpdateReamrk}",
                            clue = UpdateReamrk,
                            task = task
                        });

                    }

                    //task.remark = "起点坐标无法解析，无法寻找路径。";
                    //await irmstaskRepository.UpdateAsyncRemark(task);
                    return false;
                }
                if (endCell == null)
                {
                    var UpdateReamrk = "目标货位无法解析，无法寻找路径。";
                    if (!string.Equals(UpdateReamrk, task.remark))
                    {

                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{UpdateReamrk}",
                            clue = UpdateReamrk,
                            task = task
                        });

                    }
                    //task.remark = "目标货位无法解析，无法寻找路径。";
                    //await irmstaskRepository.UpdateAsyncRemark(task);
                    return false;
                }

                #endregion

                #region 必须是同一层
                //Z-X-Y
                int startLayer = task.Start_Z;
                int endLayer = task.End_Z;
                //起点终点不同层的 不能执行
                if (startCell.f_z != endCell.f_z)
                {
                    var updateRemark = "小车当前坐标和目标货位不在同一层，无法生成移动路径。";
                    if (!string.Equals(updateRemark, task.remark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateRemark}",
                            clue = updateRemark,
                            task = task
                        });
                        //task.remark = "小车当前坐标和目标货位不在同一层，无法生成移动路径。";
                        //await irmstaskRepository.UpdateAsyncRemark(task);
                    }
                    return result;
                }
                #endregion

                #region 注释
                //查出当前任务号 在小任务里面有没有   没有才能进行后续
                //var _rmsInstructionsRep = await irmInstructionsRepository.GetRMSInstructionsList();
                //Rms_instructions rmsInstructions =  _rmsInstructionsRep.Where(a => a.task_no == task.Task_no).First();
                #endregion

                #region   算 路生成路
                Rms_instructions rmsInstructions = await irmInstructionsRepository.GetRMSInstructionsFirst(task);

                // 没有这个指令才去生成，有了就不生成了
                if (rmsInstructions == null)
                {
                    #region 调用A*算法

                    #region  注释
                    //这里从货位表中获取节点属性，必须过滤层，只获取当前层的节点
                    //var _cellRep = await cellCommonRepository.GetCell();
                    //var allNode = _cellRep.AsQueryable().Where(a => a.f_z == startCell.f_z).ToList();
                    #endregion

                    //判断下当前层的任务数  用来 系数用的 
                    var CurLayerAllOutTask = await irmstaskRepository.GetAllOutTasK(task.Start_Z);
                    var allNode = await cellCommonRepository.GetAllCurCell(startLayer);
                    //取出当前层的所有除了自己其他空闲车的所有位置  排除任务起点终点
                    var allOtherRmsLocat = await rmsvehiclesRepository.GetCurrentCellRmsVehicleExcptSelf(task.Start_Z, task.Rms_no);

                    #region 空车或满载  调用算法空车还是满载 不用开关判断
                    bool emptyCar = false;

                    var devinfo = cGetInfo.GetDeviceInfo(task.Rms_Id);

                    //判断逻辑有货的
                    ushort luoji = await GetRmsLogicHaveGoods(task);
                    if (luoji == 2 && devinfo.SplitByte_0 == 0)  
                    {
                        //无货 空车
                        emptyCar = true;
                    }
                    #endregion

                    #region  （满载）出库区域 连续出库的车  入库车规避路径    特殊逻辑  有特殊点 
                    //满载 特殊逻辑   满载 是入库任务时候 尽量不走哪
                    if (emptyCar == false)
                    {
                        //如果是入库任务 不让占用出库的主轨道
                        //LJ3后工序特殊逻辑  
                        #region
                        //if (task.task_kind == 1)
                        //{
                        //    //所有分车的任务
                        //    var BusyVehicleTask = await irmstaskRepository.GetAllNotBusyTasK();
                        //    if (BusyVehicleTask != null )
                        //    {
                        //        //取出所有分车任务中出库任务的数量
                        //        var outCount = BusyVehicleTask.Where(a => a.task_kind == 2 && a.Start_Z == startLayer && ).Count();

                        //        //并且这会还有入库任务
                        //        var inCount = BusyVehicleTask.Where(a => a.task_kind == 1 && a.Start_Z == startLayer).Count();


                        //        if (outCount > 1 && inCount > 0)
                        //        {
                        //            allOtherRmsLocat.Capacity += 4;
                        //            for (int i = 4; i <= 7; i++)
                        //            {

                        //                //string strIntersection = commonOption.GetCellFromZXY(rmsTasks.End_Cell)?.cell_code_wms switch
                        //                //{
                        //                //    { Length: > 0 } cellCode => commonOption.GetDictValue($"{cellCode}截取点"),
                        //                //    _ => "None"
                        //                //};

                        //                //strIntersection = $"{intZ:D2}-{strIntersection}";


                        //                allOtherRmsLocat.Add($"{startLayer:D2}-{i:D2}-19");
                        //            }


                        //            //有连续出库 不让车走连续出库的主轨 
                        //            //aStarAlgorithmMapp.SetMappNodeState(4, 19, MapCellState.Wall);
                        //            //aStarAlgorithmMapp.SetMappNodeState(5, 19, MapCellState.Wall);
                        //            //aStarAlgorithmMapp.SetMappNodeState(6, 19, MapCellState.Wall);
                        //            //aStarAlgorithmMapp.SetMappNodeState(7, 19, MapCellState.Wall);
                        //        }
                        //    }
                        //}
                        #endregion
                        ////先判断当前层有没有连续出库任务
                        //var _rmsTask = await irmstaskRepository.GetDevices();
                        ////z-x-y   z-1-20
                        //var CurrentEndCell = startCell.f_z.ToString() + "-01-20";
                        ////判断出库数量
                        //var rmsTaskCount = _rmsTask.Where(a => startCell.f_z.ToString().Contains(a.Start_Z.ToString()) && a.End_Cell.Contains(CurrentEndCell)).Count();

                        #region 载货情况去掉正在进行入库 和 移库等其他类型占用货位拆分路径情况
                        //移除正在直行任务的   
                        //取出所有不是出库的任务 正在执行的并且步骤是3的   将这这些任务的终点 取出
                        //判断对应终点是不是双货位组  是的话  整个货位组的货位不能走车了
                        var tempTask = CurLayerAllOutTask.Where(t => t.task_kind != 2 && t.status >= 3).ToList();

                        foreach (var itempTask in tempTask)
                        {
                            var tempCell = commonOption.GetCellFromZXY(itempTask.End_Cell);
                            if (tempCell == null && tempCell.cell_type == 1 && tempCell.group_cell.Contains("#"))
                            {
                                var sameCellGroup = commonOption.GetAllSameGroupString(tempCell.group_cell);

                                if (sameCellGroup != null)
                                {
                                    string[] cellArray = sameCellGroup?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
                                    foreach (var itemNoCell in cellArray)
                                    {
                                        allOtherRmsLocat.Add(itemNoCell);
                                    }
                                }
                            }
                        }

                        #endregion
                    }
                    #endregion

                    #region （空载）每一层起点在出库区域，货位，则同组货位有任务的位置不可经过（只考虑下面有任务的，不考虑上面的位置）

                    //当前起点的同组货位  存在不存在出库任务  存在出库任务 当前起点的同组货位移除
                    //只有逻辑无货，即空车时才会考虑此逻辑

                    //考虑 空车  空车去出库区域  出库区域配置下
                    //计划的是把出库区域做一个交通灯的逆时针走车的规划  空车不让他
                    //类似于集中出库的出库口  如果有连续出库任务 车就逆时针往下走
                    if (emptyCar == true)
                    {
                        #region 旧代码
                        ////有入库和出库同时存在 控制空车往下走
                        //if (CurLayerAllOutTask.Count() > 1)
                        //{
                        //    var rukuCount = CurLayerAllOutTask.Where(a => a.task_kind == 2).ToList();
                        //    if (rukuCount.Count > 1 && task.task_kind < 90)
                        //    {
                        //        //这个区域 空车 有出库任务时候  控制往走 有集中出库的时候
                        //        if (startCell.f_x > 4 && startCell.f_x < 11 && startCell.f_y > 19 && startCell.f_y < 26)
                        //        {
                        //            //取出起点的同组货位 除了自己的 往上的所有货位
                        //            var _groupOtherCells = await cellCommonRepository.GetGroupCellExceptSelf(startCell);
                        //            var groupOtherCells = _groupOtherCells.Where(a => a.f_y < startCell.f_y);
                        //            //拼接成串
                        //            StringBuilder sb = new StringBuilder();
                        //            if (groupOtherCells?.Any() == true)
                        //            {
                        //                foreach (var sameGroupCell in groupOtherCells)
                        //                {
                        //                    sb.Append(sameGroupCell.cell_code).Append(";");
                        //                }
                        //            }
                        //            string groupOtherCellsCode = sb.ToString();

                        //            //取出任务列表里有当前 往上货位为起点终点的任务

                        //            var groupOtherCellHaveTask = await irmstaskRepository.GetAllTaskSameGroup(groupOtherCellsCode);

                        //            foreach (var ta in groupOtherCellHaveTask)
                        //            {

                        //                var taStartCell = commonOption.GetCellFromZXY(ta.Start_cell);
                        //                if (taStartCell.group_cell == startCell.group_cell && taStartCell.cell_code != startCellCode && taStartCell.cell_code != endCellCode)
                        //                {
                        //                    if (ta.status == 1)
                        //                    {
                        //                        allOtherRmsLocat.Add($"{startLayer:D2}-{taStartCell.f_x:D2}-{taStartCell.f_y:D2}");
                        //                        //   aStarAlgorithmMapp.SetMappNodeState((int)taStartCell.f_x, (int)taStartCell.f_y, MapCellState.Wall);
                        //                        // ms.SetMappValue((int)taStartCell.FX, (int)taStartCell.FY, MapCellState.Wall);
                        //                    }
                        //                }
                        //                var taEndCell = commonOption.GetCellFromZXY(ta.End_Cell);
                        //                if (taEndCell.group_cell == taEndCell.group_cell && taEndCell.cell_code != startCellCode && taEndCell.cell_code != endCellCode)
                        //                {
                        //                    if (ta.status > 1)
                        //                    {
                        //                        allOtherRmsLocat.Add($"{startLayer:D2}-{taEndCell.f_x:D2}-{taEndCell.f_y:D2}");
                        //                        // ms.SetMappValue((int)taEndCell.FX, (int)taEndCell.FY, MapCellState.Wall);
                        //                        //  aStarAlgorithmMapp.SetMappNodeState((int)taEndCell.f_x, (int)taEndCell.f_y, MapCellState.Wall);
                        //                    }
                        //                }
                        //                ////去除起点终点
                        //                //if (allOtherRmsLocat != null)
                        //                //{
                        //                //    allOtherRmsLocat.RemoveAll(cell => cell == task.Start_cell || cell == task.End_Cell);
                        //                //}
                        //            }

                        //        }
                        //    }
                        //}
                        #endregion
                    }
                    #endregion

                    #region   地图制作

                    //var cheackCellEnd = commonOption.GetCellFromZXY(task.End_Cell);
                    // var cellgroupEnd =  commonOption.GetGroupCellCodeExceptSelf(cheackCellEnd);
                    //var cheackCellStart = commonOption.GetCellFromZXY(task.Start_cell);
                    //var cellgroupStart = commonOption.GetGroupCellCodeExceptSelf(cheackCellStart);
                    //if (allOtherRmsLocat != null)
                    //{
                    //    allOtherRmsLocat.RemoveAll(cell => cell == task.Start_cell || cell == task.End_Cell|| cellgroupEnd.Contains(cell) || cellgroupStart.Contains(cell));
                    //}

                    //foreach (var item in allOtherRmsLocat)
                    //{
                    //    var cheackCelltype = commonOption.GetCellFromZXY(item);
                    //    if (cheackCelltype.cell_type == 10)
                    //    {
                    //        allOtherRmsLocat.RemoveAll(cell => cell == cheackCelltype.cell_code );
                    //    }
                    //}

                    #region 移除 自己必须走的终点通道和起点通道 和道路
                    var tempEndCell = commonOption.GetCellFromZXY(task.End_Cell);
                    var tempEndGroup = commonOption.GetGroupCellCodeExceptSelf(tempEndCell);
                    var tempStartCell = commonOption.GetCellFromZXY(task.Start_cell);
                    var tempStartGroup = commonOption.GetGroupCellCodeExceptSelf(tempStartCell);

                    // 合并过滤逻辑
                    allOtherRmsLocat?.RemoveAll(cell =>
                        cell == task.Start_cell ||
                        cell == task.End_Cell ||
                        tempEndGroup.Contains(cell) ||
                        tempStartGroup.Contains(cell) ||
                        commonOption.GetCellFromZXY(cell).cell_type == 10
                    );

                    List<WCSCELL> noRmsCell = new List<WCSCELL>();
                    if (allOtherRmsLocat != null)
                    {
                        noRmsCell = allNode.Where(a => allOtherRmsLocat.Contains(a.cell_code)).ToList();
                    }


                    #endregion
                    int vehicles = 0;
                    if (task.Rms_no != 0 && task.Rms_no != 1000)
                    {
                        vehicles = task.Rms_no;
                    }

                    //设置地图货位状态和方向  X，Y
                    await astart.MakeMappNodeState(allNode, startCellCode, endCellCode, emptyCar, noRmsCell, true, true, vehicles);
                    //在制作好地图节点后，调用此方法，制作地图节点的边方向
                    await astart.MakeMappNodeEdge(allNode, startCellCode, endCellCode, emptyCar);
                    //根据已经设置好的地图ms，生成AStarNode
                    astart.GeneralNodeListAndEdge();
                    #endregion

                    #region   拥堵系数
                    //取出合并子轨和母轨的所有路径   送货动作 出库的 不看系数 await getCoefficient()
                    Dictionary<string, int> locker = null;

                    //判断下当前层的车数
                    var curlayerCar = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(startLayer);


                    //任务数大于4个以上 车数大于1 
                    if (CurLayerAllOutTask.Count() > 4 && curlayerCar.Count() > 1)
                    {
                        //if ((task.task_kind == 2 && task.status == 3 && !emptyCar) || (task.status != 3 && task.task_kind != 2))
                        //{
                        //    locker = await getCoefficient();
                        //}

                        //需要测试  关注会不会堵死
                        //去终点的只有满载的判断
                        if (task.task_kind == 2 && task.status == 3 && emptyCar == false)
                        {
                            locker = await getCoefficient(startLayer,emptyCar);
                        }
                        //if (task.status != 3 && task.task_kind != 2)
                        //{
                        //    locker = await getCoefficient(startLayer);
                        //}
                        if (task.task_kind == 1 && task.status == 3 && emptyCar == false)
                        {
                            locker = await getCoefficient(startLayer, emptyCar);
                        }
                        //去起点是空车的
                        if (task.status == 1 && emptyCar == true)
                        {
                            locker = await getCoefficient(startLayer, emptyCar);
                        }
                    }
                    #endregion

                    var routeKeyNodes = astart.GetUsefulRouteNode(startCellCode, endCellCode, emptyCar, locker, out int allCount);


                    #endregion

                    if (routeKeyNodes == null)
                    {
                        //var updateremark = "没有路径，请检查";
                        //if (!string.Equals(updateremark, task.remark) )
                        //{
                        //    await commandBus.Execute(new UpdateRMSTaskClueCommand
                        //    {
                        //        clueLog = $"任务号{task.Task_no}{updateremark}",
                        //        clue = updateremark,
                        //        task = task
                        //    });
                        //    //task.remark = "没有路径，请检查";
                        //    //await irmstaskRepository.UpdateAsyncRemark(task);
                        //}
                       
                        _logger.LogInformation(1, "AStarGenerateMoveInstr****载货算法生成路径失败，路径上终点通道有货阻挡");
                        return false;
                    }
                    //_logger.LogInformation(1, $"AStarGenerateMoveInstr选点更新的点位内容****{routeKeyNodes.ToString()}****对应使用的车emptyCar***{emptyCar}****任务号****{task.Task_no}****条码****{task.pallet_barcode}****避让条码***{task.origin_pallet_barcode ?? "-"}");
                    result = await AStarInsertInstructionAsync(routeKeyNodes, startLayer, task, task.Rms_no.ToString());
                }

                #endregion

                return result;
            }
            catch (Exception ex)
            {
                _logger.LogInformation("AStarGenerateMoveInstr****载货算法异常****" + ex.Message);
                return false;
            }
            finally
            {
                _globalMoveInstr.Release();
            }

        }


        //private static readonly SemaphoreSlim semaphoreInstr = new SemaphoreSlim(1, 1);

        //生成移动指令时，保证不重复生成
        //  public  object rmsLockInstr = new();
        /// <summary>
        /// 1.生成非移动指令   
        /// Update KUn 3.0
        /// 1.1测试生成取货送货   3：取货（上升） 4：卸货（下降）  
        /// </summary>
        /// <param name="task">四向车任务</param>
        /// <param name="order">非移动指令的编码</param>
        public async Task<bool> GenerateNoMoveInstr(RMSTasks task, int order)
        {
            bool result = false;
            try
            {
                #region  旧代码
                //var remark = "生成非移动指令";
                //if (order == 3)
                //{
                //    remark = "非移动指令取货";
                //}
                //else if (order == 4)
                //{
                //    remark = "非移动指令放货";
                //}
                //else if (order == 5)
                //{
                //    remark = "非移动指令充电";
                //}
                //else if (order == 6)
                //{

                //    remark = "非移动指令取消充电";

                //}
                #endregion 

                var remark = order switch
                {
                    3 => "非移动指令取货",
                    4 => "非移动指令放货",
                    5 => "非移动指令充电",
                    6 => "非移动指令取消充电",
                    _ => "生成非移动指令"
                };



                //取出当前任务号在小指令列表中有没有指令  因为四向车指令是一条条生成的
                var rmsInstructions =await irmInstructionsRepository.GetRMSInstructionsFirst(task);
                // 没有这个指令才去生成，有了就不生成了
                if (rmsInstructions == null)
                {
                    //判断车表里面有没有这个车
                    var rms =await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(task.Rms_Id));
                    if (rms != null)
                    {

                        //插入指令表
                        int instrNo = await GetRmsInstructionNoAsync();
                        //   int instrNo =  GetRmsInstructionNoAsync().GetAwaiter().GetResult();
                        Rms_instructions bean = new();
                        bean.task_no = task.Task_no;
                        bean.instructions_no = instrNo;
                        bean.task_kind = task.status;
                        bean.instructions_level = Convert.ToInt32(task.task_level);
                        bean.rms_no = task.Rms_no;
                        bean.remark = remark;
                        bean.device_command_index = order;
                        bean.status = 0;
                        bean.start_cell = rms.current_cell;
                        bean.end_cell = rms.current_cell;
                        bean.current_cell = "-";
                        bean.locked_cell = "-";
                        bean.pallet_barcode = task.pallet_barcode;
                        bean.create_time = DateTime.Now;
                        bean.CommandType = task.task_kind;

                        result = await irmInstructionsRepository.InsertInstructionsTask(bean);

                        #region  特殊指令预留的  (5 充电开始 6 充电结束  3取货上升  4卸货下降)
                        //4 是卸货  小车放货
                        //if (order == 4)
                        //{
                        //    if (task.EndCell == "01-11-06" || task.EndCell == "02-11-06")
                        //    {
                        //        //插入指令表
                        //        instrNo = GetRmsInstructionNo();

                        //        RMSInstructions bean2 = new();
                        //        bean2.InstructionsNo = instrNo;
                        //        bean2.TaskNo = task.TaskNo;
                        //        bean2.InstructionsLevel = Convert.ToInt32(task.TaskLevel);
                        //        bean2.Status = 0;
                        //        bean2.TaskKind = 0;
                        //        bean2.RmsNo = task.RmsNo;
                        //        bean2.DeviceCommandIndex = 7;
                        //        bean2.StartCell = task.EndCell;
                        //        bean2.EndCell = task.EndCell;
                        //        bean2.CurrentCell = "";
                        //        bean2.PalletBarcode = task.PalletBarcode;
                        //        result = _rmsInstructionsRep.CopyNew().Insert(bean2);
                        //    }

                        //    task.Status = 5;
                        //    task.Remark = "已插入放下指令。";
                        //}
                        //if (order == 5)
                        //{
                        //    task.Remark = "已插入顶起指令。";
                        //}

                        //_rmsTaskRep.CopyNew().Update(task);
                        #endregion
                    }
                    else
                    {
                        var UpdateRemark = "找不到四向车。";
                        if (!string.Equals(task.remark, UpdateRemark))
                        {
                            await commandBus.Execute(new UpdateRMSTaskClueCommand
                            {
                                clueLog = $"任务号{task.Task_no}{UpdateRemark}",
                                clue = UpdateRemark,
                                task = task
                            });


                            //task.remark = UpdateRemark;
                            //await irmstaskRepository.UpdateAsyncRemark(task);
                        }
                        return result;
                    }
                }

            }
            catch (Exception ex)
            {
               
                _logger.LogInformation("GenerateNoMoveInstr****生成非移动指令" +ex.Message);
                //return false;
                throw new Exception("GenerateNoMoveInstr", ex);
            }
            return result;
        }

        // rmsSelcect 用来保证一个车不会被多个任务同时选择
        private static readonly SemaphoreSlim semaphore1 = new SemaphoreSlim(1, 1);



        /// <summary>
        /// 选车更新rmstask中的rmsno和status=1,   kevin
        /// 取出出库对应的入库站台有没有任务  
        /// </summary>
        /// <param name="task">当前起点有无任务</param>
        /// <param name="selectRms">要避让车的信息</param>
        /// <returns></returns>
        public async Task<bool> TaskAlreadSelectRmsUpdateInfoAsync(RMSTasks task, Rms_vehicles selectRms)
        {
            //线程锁 防止并发
            await semaphore1.WaitAsync();
            try
            {
                //Update KUn 防止多线程并发问题
                if (task.status == 1)
                {
                    return false;
                }

                //1.如果是该车有任务不选择  2.当前任务没选车的

                ////这车被选了没
                //var rmsAlreadyHaveTask = await irmstaskRepository.GetRmsTask(selectRms);
                ////数量
                //var rmsAlreadyHaveTaskCount = rmsAlreadyHaveTask.Count();

                //当前车对应的任务数
                var rmsAlreadyHaveTaskCount = await irmstaskRepository.GeVehicleNumberTask(selectRms);
              

                //限制下  one Vhical one Task
                //2. 查出当前的任务列表 查出当前执行任务号的任务  并且当前车号任务没进行选车的数量
                //查询下该任务有没有车
                // var taskAlreadyHaveRms = (await irmstaskRepository.GetDevicesList()).AsQueryable().Where(a => a.Task_id == task.Task_id && (a.Rms_no == 0 || a.Rms_no == 1000) && a.Rms_Id == 0).Count();

                //当前任务没分车
                var taskAlreadyHaveRms = (await irmstaskRepository.GetSpecialTaslList(task.Task_no)).Count;

                int rmsNo = 0;
                int.TryParse(selectRms.rms_name, out rmsNo);
                if (rmsNo == 0)
                {
                    _logger.LogInformation(2, "TaskAlreadSelectRmsUpdateInfoAsync车号转换失败:" + selectRms.rms_name + "对应任务为：" + task.Task_no);
                    return false;
                }

                //如果该车有任务，无论是正常任务还是避让任务，都不选择,   如果该任务已有车，也不选择
                if (rmsAlreadyHaveTaskCount == 0 && taskAlreadyHaveRms == 1 && task.Rms_no != rmsNo)
                {
                    //主要更新RmSTask  1.任务状态  2. 车号ID 和NO  3.备注
                    task.status = 1;
                    task.Rms_Id = selectRms.rms_id;
                    task.Rms_no = rmsNo;
                    task.remark = "选车完成，去往起点";
                    task.update_time = DateTime.Now;
                    await irmstaskRepository.AlreadSelectRmsUpdate(task);


                    //string Message = "****任务条码：" + task.pallet_barcode + "****选车" + selectRms.rms_name + "，****并生成从当前位置" + selectRms.current_cell + "****去起点" + task.Start_cell + "的指令" + "。电量：" + selectRms.battey;
                    //_logger.LogInformation(1,"ActionName:TaskAlreadSelectRmsUpdateInfoAsync****" + "TaskBarcode:" + task.pallet_barcode.ToString() + Message);

                    _logger.LogInformation(1,
                      $"ActionName:TaskAlreadSelectRmsUpdateInfoAsync****TaskBarcode:{task.pallet_barcode}****任务条码：{task.pallet_barcode}****选车{selectRms.rms_name}，****并生成从当前位置{selectRms.current_cell}****去起点{task.Start_cell}的指令。电量：{selectRms.battey}");
                    return true;
                }
                else
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "TaskAlreadSelectRmsUpdateInfoAsync****方法异常"+ ex.ToString());
                return false;
            }
            finally
            {

                semaphore1.Release();

            }
        }


        /// <summary>
        /// 返回四向车后续要锁定的所有货位(去掉多锁定的一个货位)  
        /// 预留逻辑  
        /// 如果适配的四向车
        /// 这是按找终点位置找的  是通用写法 适配 多加或者没加点的
        /// 入参 车号
        /// </summary>
        public async Task<string> GetOneRmsLaterLockedCell(string rmsNo)
        {


            var _rmsInstructionsRep = await irmInstructionsRepository.GetRms_instructionsAsc(Convert.ToInt32(rmsNo));
            //取出当前车的小任务 按照小任务号排序
              var instructions = _rmsInstructionsRep.AsQueryable().OrderBy(a => a.instructions_no).ToList();



            //取出车号对应的小任务  升序排列
            StringBuilder lockedCellsSB = new();

            foreach (var instr in instructions)
            {
                var willStr = string.Empty;
                if (instr.locked_cell != null)
                {
                    //取出到终点位置的长度 从0开始的 返回 找到终点位置 的第一个元素     所以就是找到终点位置出现的前的所有长度
                    var endCellIndex = instr.locked_cell.LastIndexOf(instr.end_cell);
                    //终点之前得长度+ 终点自己的长度  + 一个分号长度 + 从0索引开始的长度
                    //判断终点之前的locked_Cell 长度  决定于当前长度
                    if (endCellIndex + instr.end_cell.Length + 2 <= instr.locked_cell.Length)
                    {
                        willStr = instr.locked_cell.Substring(0, endCellIndex + instr.end_cell.Length) + ";";
                    }
                    else
                    {
                        willStr = instr.locked_cell;
                    }
                }
                lockedCellsSB.Append(willStr.ToString()).Append(";");
                //break;  //只计算一条指令
            }
            string lockedCells = lockedCellsSB.ToString();
            return lockedCells;
        }



        private static readonly SemaphoreSlim BRRouteNodeAsync = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 空车避让的算法，空车找路径 
        /// 对应算法必须加线程锁  一次只能进一个线程 不能并发
        /// 得测试这个线程锁好用不好用  
        /// 1.空车避让  被动避让找最短路线就行   用严格找路算法 Kevin
        /// 载货算法为了车少走路   不浪费
        /// </summary>
        /// <param name="start"></param>
        /// <param name="end"></param>
        /// <returns></returns>
        public async Task<List<Node>>   GetBRRouteNodeAsync(WCSCELL start, WCSCELL end,int intVehicleNo, Dictionary<string, int> locker = null,List<WCSCELL> allNodeRef =null)
        {
           await BRRouteNodeAsync.WaitAsync();
            #region 调用A*算法
            List<WCSCELL> allNode = null;
            //取出当前层所有的时时货位状态
            //这里从货位表中获取节点属性，必须过滤层，只获取当前层的节点
            if (allNodeRef != null && allNodeRef.Count >0)
            {
                allNode = allNodeRef;
            }
            else
            {
                allNode = await cellCommonRepository.GetAllCurCell(start.f_z);
            }
            //var allNode = await cellCommonRepository.GetAllCurCell(start.f_z);
            //取出除了自己之外其他车的位置
            var allOtherRmsLocat = await rmsvehiclesRepository.GetCurrentCellRmsVehicleExcptSelf(start.f_z, intVehicleNo);

            //if (allOtherRmsLocat != null)
            //{
            //    allOtherRmsLocat.RemoveAll(cell => cell == start.cell_code || cell == start.cell_code);
            //}

            //var cheackCellEnd = commonOption.GetCellFromZXY(start.cell_code);
            //var cellgroupEnd = commonOption.GetGroupCellCodeExceptSelf(cheackCellEnd);
            //if (allOtherRmsLocat != null)
            //{
            //    allOtherRmsLocat.RemoveAll(cell => cell == start.cell_code ||  cellgroupEnd.Contains(cell) || cellgroupEnd.Contains(cell));
            //}

            //foreach (var item in allOtherRmsLocat)
            //{
            //    var cheackCelltype = commonOption.GetCellFromZXY(item);
            //    if (cheackCelltype.cell_type == 10)
            //    {
            //        allOtherRmsLocat.RemoveAll(cell => cell == cheackCelltype.cell_code);
            //    }
            //}

            #region  移除 终点通道  货位  起点货位   轨道
            if (allOtherRmsLocat != null)
            {
                // 合并重复的移除条件（原两处判断相同cell的逻辑）
                allOtherRmsLocat.RemoveAll(cell => cell == start.cell_code);

                // 获取终点单元格组并移除相关项（去重判断条件）
                var cheackCellEnd = commonOption.GetCellFromZXY(start.cell_code);
                var cellgroupEnd = commonOption.GetGroupCellCodeExceptSelf(cheackCellEnd);
                allOtherRmsLocat.RemoveAll(cell => cellgroupEnd.Contains(cell));

                // 筛选并移除类型为10的单元格（使用LINQ简化循环）
                var type10Cells = allOtherRmsLocat
                    .Select(cell => commonOption.GetCellFromZXY(cell))
                    .Where(cell => cell.cell_type == 10)
                    .Select(cell => cell.cell_code)
                    .ToList();

                allOtherRmsLocat.RemoveAll(type10Cells.Contains);
            }


            List<WCSCELL> noRmsCell = new List<WCSCELL>();
            if (allOtherRmsLocat != null)
            {
                noRmsCell = allNode.Where(a => allOtherRmsLocat.Contains(a.cell_code)).ToList();
            }

            #endregion







            var emptyCar = true;

            //List<WCSCELL> noRmsCell = allNode.Where(a => allOtherRmsLocat.Contains(a.cell_code)).ToList();
           await astart.MakeMappNodeState(allNode, start.cell_code, end.cell_code, emptyCar, noRmsCell,false);

            await astart.MakeMappNodeEdge(allNode, start.cell_code, end.cell_code, emptyCar);
            //根据已经设置好的地图ms，生成AStarNode
            astart.GeneralNodeListAndEdge();

            // Dictionary<string, int> locker = await getCoefficient();
            //就近避让不考虑系数 因为基本都在出库口 让他们排队
            //Update KUn 5.0 避让路径计算纳入 layer 拥堵系数 升级
            //Dictionary<string, int> locker = null;
            var routeKeyNodes = astart.GetUsefulRouteNode(start.cell_code, end.cell_code, emptyCar, locker, out int allCount);
            #endregion
            BRRouteNodeAsync.Release();
            return routeKeyNodes;
        }

        /// <summary>
        ///常用计算当前任务朝向的逻辑
        /// </summary>
        public enum Direction
        {
            //起点和终点相同 
            None=0,
            Up=1,
            Down=2,
            Left=3,
            Right=4
        }
        /// <summary>
        /// 用 X 和 Y 计算任务方向  用向量计算的
        /// </summary>
        /// <param name="startX"></param>
        /// <param name="startY"></param>
        /// <param name="endX"></param>
        /// <param name="endY"></param>
        /// <returns></returns>
        public  Direction GetDirection(int startX, int startY, int endX, int endY) =>
       (endX - startX, endY - startY) switch
       {
       //水平方向优先（|dx| ≥ |dy|）
           var (dx, dy) when Math.Abs(dx) >= Math.Abs(dy) =>
               dx switch
               {
                   > 0 => Direction.Right,
                   < 0 => Direction.Left,
                   _ => Direction.None // 特殊情况：dx=dy=0
               },
           //垂直方向优先（|dx| < |dy|）
           var (_, dy) =>
               dy switch
               {
                   > 0 => Direction.Down,
                   < 0 => Direction.Up,
                   _ => Direction.None // 特殊情况：dx=dy=0
               }
       };



        /// <summary>
        /// 避让算法部分
        /// </summary>
        public class LockedPair
        {
            public int waitNext { get; set; }
            public int current { get; set; }
        }

        /// <summary>
        /// 检测环的存在
        /// </summary>
        public List<int> GetOneLockLianSimple(List<LockedPair> lockedlian)
        {
            List<int> cycleNodes = new List<int>();

            try
            {
                Graph3 graph = new Graph3();

                // 添加边表示进程之间的等待关系
                //构建当前链表   不会出现 1-1的自环边
                foreach (var pair in lockedlian)
                {
                    graph.AddEdge(pair.current, pair.waitNext);
                }

                // 检测图中是否存在环，即是否存在死锁
                graph.IsCyclic(cycleNodes);
            }
            catch (Exception ex)
            {
               //string TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
               //string ActionName = "死锁判定，发生异常";
               //string Message = ex.Message + ex.StackTrace;
            }

            return cycleNodes;
        }



        /// <summary>
        /// 判断对向依赖
        /// </summary>
        /// <param name="lockedlian"></param>
        /// <returns></returns>
        public List<List<int>> GetOneLockLianSimpleDouble(List<LockedPair> lockedlian)
        {
            // 存储所有有向边（u→v）
            HashSet<Tuple<int, int>> edges = new HashSet<Tuple<int, int>>();
            // 存储已处理的节点（避免重复分组）
            HashSet<int> processedNodes = new HashSet<int>();
            // 最终结果：每个子列表代表一组对向依赖（如[1,2]、[3,4]）
            List<List<int>> mutualGroups = new List<List<int>>();

            try
            {
                // 1. 收集所有有向边
                foreach (var pair in lockedlian)
                {
                    int u = pair.current;
                    int v = pair.waitNext;
                    edges.Add(Tuple.Create(u, v));
                }

                // 2. 遍历所有边，检测对向关系并分组
                foreach (var edge in edges)
                {
                    int u = edge.Item1;
                    int v = edge.Item2;

                    // 跳过已处理的节点或自环（u == v）
                    if (u == v || processedNodes.Contains(u) || processedNodes.Contains(v))
                        continue;

                    // 检测是否存在对向边（v→u）
                    if (edges.Contains(Tuple.Create(v, u)))
                    {
                        // 新增一组对向关系
                        mutualGroups.Add(new List<int> { u, v });
                        // 标记这两个节点为已处理，避免重复分组
                        processedNodes.Add(u);
                        processedNodes.Add(v);
                    }
                }
            }
            catch (Exception ex)
            {
                // 异常处理
                _logger.LogInformation(1, "GetOneLockLianSimpleDouble****方法异常:"+ex.Message);
            }

            return mutualGroups;
        }




        // rmsSelcect 用来保证一个车不会被多个任务同时选择
        public static object rmsSelcectLock = new();
        /// <summary>
        /// 检查是否有死锁   Kevin
        ///  堵死的时候判断
        /// </summary>
        public async Task CheckDeathLock()
        {
            try
            {
                #region 1.找出所有无法执行的指令（被其他车挡住的）  阻挡住不能解锁的车   找出任务被其他车阻挡的  堵死的时候判断  
                //reamrk 字段上 路径有其他车辆 
                var allInstr = await irmInstructionsRepository.GetOnWayOtherCarInstructionsList("路径上有其他车辆");

                //当前车  和 阻挡他的车
                List<LockedPair> lockedRms = new();
                //所有车信息
                List<Rms_vehicles> allRms = await rmsvehiclesRepository.GetRMSVehicleList();

                foreach (var instr in allInstr)
                {
                    var remarkMess = instr.remark.Split("车号：");
                    if (remarkMess.Length > 1)
                    {
                        var remark = remarkMess[1].Split('。');
                        if (int.TryParse(remark[0], out int rmsNo) == true)
                        {
                            //当前车    阻挡他的车
                            lockedRms.Add(new LockedPair() { current = Convert.ToInt32(instr.rms_no), waitNext = rmsNo });
                        }
                    }
                }
                #endregion

                #region   2.判断是不是就是堵死了,死锁的判定

                #region   1.取出所有死锁车倒序链表
                //List<int> outCycleNodes = [3, 2, 1]
                //取出死锁 车的倒叙链表
                var lian = GetOneLockLianSimple(lockedRms);
                var doublelian = GetOneLockLianSimpleDouble(lockedRms);
                if (lian.Count == 0)
                {
                    return; //未发生死锁
                }
                #endregion


                #region  2.记录死锁的日志
                StringBuilder sw2 = new();

                sw2.Append("死锁的发生：");

                //链表倒序是解决最后一个就全解决了
                foreach (var rms in lian)
                {
                    var ins = allInstr.Where(a => a.rms_no == rms).FirstOrDefault();
                    if (ins != null)
                    {
                        sw2.Append("指令-").Append(ins.instructions_no).Append(",").Append(ins.rms_no).Append(",起点：").Append(ins.start_cell).Append("，终点：").Append(ins.end_cell).Append("。");
                    }
                }

                string Message = sw2.ToString();
                _logger.LogInformation(1, "DeathLock****发生死锁****：" + Message);
                #endregion


                #endregion

                #region 如果某台四向车有避让任务，则不生成新的避让任务 
                string thisLianRms = string.Empty;
                foreach (var oneNode in lian)
                {
                    thisLianRms += oneNode + ";";
                }

                //取出所有任务
                var _rmsTaskRep = await irmstaskRepository.GetDevicesList();

                //取出所有死锁车里面有避让任务 车对应的任务
                var thisLianBRTask = _rmsTaskRep.AsQueryable().Where(a => thisLianRms.Contains(a.Rms_no.ToString()) && a.pallet_barcode == a.Rms_no.ToString()).ToList();



                //取出所有有避让任务的四向车
                // var thisLianBRTask = await irmstaskRepository.GetAllVehicalHas100(thisLianRms);
                #endregion>	


                #region 双向链对向去起点任务取消重新选车
                //双向链避免对向交叉起点这种
                if (doublelian.Count() != 0)
                {
                    string doublethisLianRms = string.Empty;
                    foreach (var DoneNode in doublelian)
                    {
                        List<string> stringList = DoneNode.ConvertAll(num => num.ToString());
                        var DoubleToStartLianBRTask = _rmsTaskRep.AsQueryable().Where(a => stringList.Contains(a.Rms_no.ToString()) && a.pallet_barcode != a.Rms_no.ToString() && a.status == 1).ToList();

                        if (DoubleToStartLianBRTask.Count() == 2)
                        {
                            #region 取消对向去起点的任务
                            foreach (var needT in DoubleToStartLianBRTask)
                            {
                                // 同时启动两个异步操作
                                //Task deleteTask = irmInstructionsRepository.DeleteInstructionTask(oriTask.Task_no);
                                //Task updateTask = irmstaskRepository.updateRmsStatusAndClearVehicalNo(oriTask.Task_no);
                                //// 等待两个任务都完成
                                //await Task.WhenAll(deleteTask, updateTask);

                                await irmstaskRepository.updateRmsStatusAndClearVehicalNo(needT.Task_no);
                                await irmInstructionsRepository.DeleteInstructionTask(needT.Task_no);
                                return;
                            }
                            #endregion
                        }
                    }
                }
                #endregion
                //if (thisLianBRTask.Count() > 0)

                #region 1.如果只有避让任务，没有其他任务，则取消避让任务  先对避让任务 不带货任务下手 
                var someLogicNotReturn = false;

                #region 标记994 将死锁任务优先级标记为994

                var deathAlarmTem = allInstr.Where(a => lian.Contains(Convert.ToInt32(a.rms_no))).ToList();
                foreach (var alarmInstr in deathAlarmTem)
                {
                    await irmInstructionsRepository.UpdateRmsInstrTaskLevel(alarmInstr, commonOption.RmsDeathLock);
                }
                #endregion

                #endregion

                #region   1. 取出整个死锁链中所有锁定的货位
                //第一步，把整个链中的所有车锁定的货位找到
                StringBuilder sb = new();
                foreach (var oneNode in lian)
                {
                    _logger.LogInformation(1, "死锁车：" + oneNode.ToString());
                    string oneNodeLaterLockedCell = await GetOneRmsLaterLockedCell(oneNode.ToString());
                    sb.Append(oneNodeLaterLockedCell);
                }
                #endregion

                #region  第二步，寻找可以后退的车   和后退的货位
                //第二步，寻找可以后退的车
                Dictionary<Rms_vehicles, List<WCSCELL>> canBRRR = new();
                //可以避让的路
                List<WCSCELL> canBR = new();
                //可以避让的车
                Rms_vehicles brRms = null;

                foreach (var oneNode in lian)
                {
                    //取出死锁车辆信息  车表内容
                    var rms = allRms.Where(a => a.rms_name == oneNode.ToString()).FirstOrDefault();
                    //车当前的位置信息
                    var rmsCell = commonOption.GetCellFromZXY(rms.current_cell);

                    #region 如果某台车辆在出库口，则该车不生成避让   zxy 出库口不能退   可以加特殊的
                    //string JYCell = $"{rmsCell.f_z:D2}-01-20"; 
                    //if (rms.current_cell == commonOption.ChukuCellCodeTotal || rms.current_cell == JYCell)
                    //{
                    //    continue;
                    //}
                    #endregion

                    //找最近的路  子轨或者母轨  取出可以走的   路
                    var rmsGotoRoad = await GetHaveTaskRmsEvasionRoad(rms, sb.ToString());

                    if (rmsGotoRoad != null && rmsGotoRoad.Count > 0)
                    {
                        #region 如果这台车，存在任务避让次数超过5此，则不进行避让
                        //当前车对应的任务
                        var thisRmsHaveMoreBrTask = _rmsTaskRep.AsQueryable().Where(a => a.Rms_no.ToString() == rms.rms_name && a.br_back > 5).ToList();
                        if (thisRmsHaveMoreBrTask.Count() == 0)
                        {
                            //找到了即可
                            canBR = rmsGotoRoad;
                            brRms = rms;
                            canBRRR.Add(rms, canBR);
                            break;
                        }
                        else
                        {
                            string MessageF = thisRmsHaveMoreBrTask[0].pallet_barcode + "生成" + thisRmsHaveMoreBrTask[0].br_back + "次避让任务，不再生成" + rms.rms_name + "的避让任务";
                            _logger.LogInformation("DeathLock****第二步10****" + MessageF);

                            continue;
                        }
                        #endregion
                    }
                    else
                    {
                        //sb是锁定的货位 所有锁定的货位   找20个
                        rmsGotoRoad = await GetHaveTaskRmsEvasionRoad22222(rms, sb.ToString());
                        if (rmsGotoRoad != null && rmsGotoRoad.Count > 0)
                        {
                            #region 如果这台车，存在任务避让次数超过5此，则不进行避让
                            var thisRmsHaveMoreBrTask = _rmsTaskRep.AsQueryable().Where(a => a.Rms_no.ToString() == rms.rms_name && a.br_back > 5).ToList();
                            if (thisRmsHaveMoreBrTask.Count() == 0)
                            {
                                //找到了即可
                                canBR = rmsGotoRoad;
                                brRms = rms;
                                canBRRR.Add(rms, canBR);
                                break;
                            }
                            else
                            {
                                _logger.LogInformation("DeathLock****第二步20****" + thisRmsHaveMoreBrTask[0].pallet_barcode + "生成" + thisRmsHaveMoreBrTask[0].br_back + "次避让任务，不再生成" + rms.rms_name + "的避让任务");
                                continue;
                            }
                            #endregion
                        }
                    }
                }
                #endregion

                #region    第三步，生成避让任务
                //第三步，生成避让任务
                if (canBRRR.Count > 0)
                {
                    if (canBR != null && canBR.Count() > 0)
                    {
                        #region  插入避让任务

                     



                        var curTaskkindCount = _rmsTaskRep.AsQueryable().Where(a => a.Rms_no == brRms.rms_id).ToList();
                        var alreadyHaveBRTaskCount = _rmsTaskRep.AsQueryable().Where(a => a.pallet_barcode == brRms.rms_name).Count();

                        if (alreadyHaveBRTaskCount == 0 || curTaskkindCount.Count() == 1)
                        {




                            #region 避让任务，要关联原任务的条码  
                            string originTaskPalletBarcode = string.Empty;
                            var originTask = _rmsTaskRep.AsQueryable().Where(a => a.Rms_no.ToString() == brRms.rms_name).First();
                            if (originTask != null)
                            {
                                originTaskPalletBarcode = originTask.pallet_barcode;
                            }
                            #endregion


                    


                              var entity = new RMSTasks
                            {

                                Task_no = await commonOption.GetRmsTaskNo(serviceProvider),
                                Relative_task_no = -1,
                                Start_Device = canBR[0].lane_way,
                                End_Device = canBR[0].lane_way,
                                Start_cell = brRms.current_cell,
                                //Start_cell = canBR[0].cell_code,
                                End_Cell = canBR[0].cell_code,
                                Current_Cell = "-",
                                Rms_Id = brRms.rms_id,
                                Rms_no = Convert.ToInt32(brRms.rms_name),
                                pallet_barcode = brRms.rms_name,
                                status = 3, //要用载货算法
                                origin_pallet_barcode = originTaskPalletBarcode,
                                deal_flag = 0,
                                task_level = 0,
                                remark = "死锁自动回退任务",
                                task_kind = 100,
                                br_back = 0,
                                create_time = DateTime.Now,
                                Start_Z = brRms.current_layer,
                                End_Z = brRms.current_layer,
                                Error_SplitStatus = 0

                                //BrBack = 1,
                                //Wait_Rms = thisLianRms

                            };
                            var result = await irmstaskRepository.RMSInsertNewTask(entity);
                            if (result)
                            {
                                #region 原任务增加了避让任务，原任务的brback字段加1
                                try
                                {
                                    if (originTask != null)
                                    {
                                        int brCount = 0;
                                        if (originTask.br_back != null)
                                        {
                                            brCount = (int)originTask.br_back;
                                        }
                                        brCount++;
                                        //修改Brback 字段irmstaskRepository
                                        var res = await irmstaskRepository.UpdateAsyncBrBack(originTask.Task_no, brCount);
                                        string MessageBr = originTask.pallet_barcode + "生成避让任务的次数：" + brCount;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    _logger.LogInformation(1, "死锁插入避让任务****异常****" + ex.Message);
                                }
                                #endregion



                                #region 判断当前车任务是不是直行 + 直行的  是的话删除对应的现在的小任务   直行+直行避让了 下一段起点就对应不上了  发送还不校验
                                var curInstructions = await irmInstructionsRepository.GetInstructionsByBarcode(originTaskPalletBarcode);
                                var firstInstructions = curInstructions.FirstOrDefault();
                                if (firstInstructions != null)//&& (string.Equals(firstInstructions.Cache_locked_cell, "-") || string.Equals(firstInstructions.Cache_end_cell, "-"))
                                {
                                    //删除当前小任务
                                   await irmInstructionsRepository.DeleteInstructionTask(originTask.Task_no);
                                    _logger.LogInformation(1,"死锁算法中删除直行+直行任务第二段，任务号:"+ originTask.Task_no.ToString());
                                }
                                #endregion


                                return;
                            }
                            else
                            {
                                _logger.LogInformation("DeathLock****插入死锁任务异常****" + "死锁的车，插入避让任务时，失败。" + brRms.rms_name);

                                #region 取消避让任务
                                foreach (var needT in thisLianBRTask)
                                {
                                    //找到有避让任务死锁车对应的正常任务  大任务   
                                    //找到存在避让任务的死锁车  判断他有没有除了避让任务之外的任务  没有删除当前任务
                                    var originTask1 = _rmsTaskRep.AsQueryable().Where(a => a.pallet_barcode != needT.Rms_no.ToString() && a.Rms_no == needT.Rms_no).ToList();
                                    if (originTask1.Count() == 0)
                                    {
                                        //只有避让任务的    包含小黑屋任务

                                        //先把指令改为-1  大任务删除的时候会一起删除对应的小任务
                                        //修改没发送的小任务状态为 -1  不会在发
                                        await irmInstructionsRepository.UpdateAsyncInstructionStatus(-1, needT.Task_no, 0);
                                        //删除 大任务 避让的大任务
                                        await irmstaskRepository.updateRmsStatusByRmsNoAndBarcode(900, needT.Rms_no);

                                        //日志
                                        string MessageAvoidTaskSingle = "死锁的车，存在独立的避让任务。取消避让任务的车为：" + needT.Rms_no;
                                        _logger.LogInformation("CheckDeathLock****解锁****删除避让任务方法****" + MessageAvoidTaskSingle);
                                        return;
                                    }
                                    #region  注释
                                    //else
                                    //{
                                    //    //避让任务的车有 原任务  原任务是取货的车状态是去起点 取消当前车 避让任务 和  去起点任务 选车也清零
                                    //    //1.取出当前车对应的原任务
                                    //    var oriTask = originTask1.FirstOrDefault();
                                    //    //2.判断当前任务状态 
                                    //    if (oriTask.status == 1)
                                    //    {
                                    //        //3.去起点的任务是可以取消的  取消去起点的任务   和 当前的避让任务   
                                    //        //4.不用解锁  让后续的车先不来这  在send里会有空闲车解锁对应锁定货位的逻辑
                                    //        //1.删除对应的小任务   2.同时修改对应大任务状态为 0  选中车号清 0
                                    //        //await  irmInstructionsRepository.DeleteInstructionTask(oriTask.Task_no);
                                    //        //await irmstaskRepository.updateRmsStatusAndClearVehicalNo(oriTask.Task_no);

                                    //        // 同时启动两个异步操作

                                    //        //Task updateTask = irmstaskRepository.updateRmsStatusAndClearVehicalNo(oriTask.Task_no);
                                    //        //Task deleteTask = irmInstructionsRepository.DeleteInstructionTask(oriTask.Task_no);
                                    //        //// 等待两个任务都完成
                                    //        //await Task.WhenAll(deleteTask, updateTask);

                                    //        await irmstaskRepository.updateRmsStatusAndClearVehicalNo(oriTask.Task_no);
                                    //        await irmInstructionsRepository.DeleteInstructionTask(oriTask.Task_no);

                                    //        return;
                                    //    }

                                    //}
                                    #endregion
                                    #region 如果避让任务的插入时间，小于10秒，防止任务还没进行执行的
                                    DateTime currentTime = DateTime.Now;
                                    TimeSpan diff = TimeSpan.Zero;

                                    if (needT.create_time.ToString() != null)
                                    {
                                        diff = (TimeSpan)(currentTime - needT.create_time);

                                    }

                                    if (diff.TotalSeconds < 20)
                                    {
                                        return;
                                    }
                                    #endregion
                                }

                                #endregion

                                #region 取消避让任务原任务 原任务状态满足的
                                //foreach (var needTk in thisLianBRTask)
                                //{
                                //    //取出避让任务对应的    原任务
                                //    var needTOrigin = _rmsTaskRep.AsQueryable().Where(a => a.pallet_barcode == needTk.origin_pallet_barcode).ToList();

                                //    #region 取消避让任务时，如果原任务的避让任务的次数大于5，则不取消，让死锁的其他车生成避让
                                //    if (needTOrigin.Count > 0 && needTOrigin[0].br_back != null && needTOrigin[0].br_back > 5)
                                //    {
                                //        //原任务是取货前的任务 包括取货
                                //        if (needTOrigin.FirstOrDefault().status == 1)
                                //        {
                                //            // 同时启动两个异步操作
                                //            Task deleteTask = irmInstructionsRepository.DeleteInstructionTask(needTOrigin.FirstOrDefault().Task_no);
                                //            Task updateTask = irmstaskRepository.updateRmsStatusAndClearVehicalNo(needTOrigin.FirstOrDefault().Task_no);
                                //            // 等待两个任务都完成
                                //            await Task.WhenAll(deleteTask, updateTask);
                                //            return;
                                //        }

                                //        //如果原任务的避让任务的次数大于5，则不取消，让死锁的其他车生成避让
                                //        //进入此处逻辑，要避开return，执行后续的死锁逻辑
                                //        someLogicNotReturn = true;
                                //    }
                                //    else
                                //    {
                                //        //原任务是取货任务之前的干掉

                                //        //独立避让任务
                                //        //先把指令改为-1
                                //        await irmInstructionsRepository.UpdateAsyncInstructionStatus(-1, needTk.Task_no, 0);
                                //        //删除 大任务 避让的大任务
                                //        await irmstaskRepository.updateRmsStatusByRmsNoAndBarcode(900, needTk.Rms_no);

                                //        string MessageA = "死锁的车，取消避让任务的车为：" + needTk.Rms_no + "，任务号：" + needTk.Task_no;
                                //        return;
                                //    }
                                //    #endregion

                                //}
                                #endregion

                            }

                        }
                        else
                        {

                            _logger.LogInformation("DeathLock***死锁避让车已经有任务****" + "死锁的车，已有避让任务。" + brRms.rms_name);
                        }
                        #endregion

                    }

                    #region   my
                    //else
                    //{
                    //    —_
                    //    string MessageSS = "死锁的车，不应该进入此逻辑，请检查。";

                    //    foreach (var rmsInOneLian in lian)
                    //    {
                    //        var instrOne = allInstr.Where(a => a.rms_no == rmsInOneLian).FirstOrDefault();
                    //        if (instrOne != null)
                    //        {
                    //            instrOne.instructions_level = commonOption.RmsDeathLock;
                    //            var reK =await irmInstructionsRepository.UpdateRmsInstrTaskLevel(instrOne, commonOption.RmsDeathLock);


                    //        }
                    //    }
                    //}
                    #endregion
                }
                else
                {
                    #region  实在找不到地方了  找避让点  对应的自由避让点 能到达的没货的货位 进去躲一下 
                    //foreach (var oneNode in lian)
                    //{
                    //    var oneRms = allRms.Where(a => a.rms_name == oneNode.ToString()).FirstOrDefault();
                    //    var oneRmsTask = _rmsTaskRep.Where(a => a.Rms_no.ToString() == oneRms.rms_name).ToList();
                    //    if (oneRmsTask.Count() == 1)
                    //    {
                    //        var rt = oneRmsTask[0];
                    //        if (rt.status == 1)
                    //        {
                    //            if (rt.pallet_barcode != rt.Rms_no.ToString())
                    //            {

                    //                var avoidtask = await irmstaskRepository.GetRmsAvoidTaskByVheNO(rt.Rms_Id);
                    //                if (avoidtask?.Any() == false)
                    //                {
                    //                    var fz = Convert.ToInt32(rt.Current_Cell.Substring(0, 2));
                    //                    var xiaoheiwuCell = await checkABBA.GetXiaoheiwuCellCode(fz, rt.Current_Cell);//rmsTasks,
                    //                    if (xiaoheiwuCell != null)
                    //                    {
                    //                        var xiaoheiwuRealCell = commonOption.GetCellFromZXY(xiaoheiwuCell);
                    //                        var rmsCell = commonOption.GetCellFromZXY(rt.Current_Cell);

                    //                        var bean = new RMSTasks
                    //                        {
                    //                            Task_no = await commonOption.GetRmsTaskNo(serviceProvider),
                    //                            Relative_task_no = -1,
                    //                            Start_Device = xiaoheiwuRealCell.lane_way,
                    //                            End_Device = xiaoheiwuRealCell.lane_way,
                    //                            Start_cell = xiaoheiwuRealCell.cell_code,
                    //                            Current_Cell = "0",
                    //                            End_Cell = xiaoheiwuRealCell.cell_code,
                    //                            Rms_Id = rt.Rms_Id,
                    //                            Rms_no = rt.Rms_Id,
                    //                            pallet_barcode = rt.Rms_Id.ToString(),
                    //                            status = 3,
                    //                            origin_pallet_barcode = "H0001",
                    //                            deal_flag = 0,
                    //                            task_level = 30,
                    //                            remark = "死锁无处避让去小黑屋",
                    //                            task_kind = 100,
                    //                            br_back = 0,
                    //                            create_time = DateTime.Now,
                    //                            Start_Z = fz,
                    //                            End_Z = fz,
                    //                            Error_SplitStatus = 0
                    //                        };


                    //                        //删除当前大任务对应的所有小任务  插入新任务

                    //                        await rmsInstructionsRepository.DeleteInstructionTask(rt.Task_no);

                    //                        await irmstaskRepository.RMSInsertNewTask(bean);

                    //                    }

                    //                }

                    //            }
                    //        }
                    //    }
                    //}
                    #endregion
                }
                #endregion

                #region 取货的车，自动删除所有指令  
                foreach (var oneNode in lian)
                {
                    var oneRms = allRms.Where(a => a.rms_name == oneNode.ToString()).FirstOrDefault();
                    //    var oneRmsCell = commonOption.GetCellFromZXY(oneRms.current_cell);
                    var oneRmsTask = _rmsTaskRep.AsQueryable().Where(a => a.Rms_no.ToString() == oneRms.rms_name).ToList();
                    if (oneRmsTask.Count() == 1)
                    {
                        //只有一个任务，才判断时取货还是送货
                        var rt = oneRmsTask[0];
                        if (rt.status == 1)
                        {
                            if (rt.pallet_barcode != rt.Rms_no.ToString())
                            {
                                //修改任务状态为600 600是死锁解不开的 取消分配的车 ，让他先避让  这样解开死锁
                                rt.status = 600;
                                var re = await irmstaskRepository.updateRmsStatusAndCancle(rt);
                                _logger.LogInformation(1, "死锁***取消选车***" + "死锁的车，无法解开。但有取货车辆，取消该任务分配的车辆，以解开死锁。" + oneRms.rms_name);
                            }
                            else
                            {
                                await irmInstructionsRepository.UpdateAsyncInstructionStatus(-1, rt.Task_no, 0);
                                rt.status = 900;
                                await irmstaskRepository.updateRmsStatus(rt);
                            }
                            return;
                        }
                    }
                }
                #endregion
            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "DeathLock方法异常****异常:" + ex.Message);
                return;
            }
        }





        private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1, 1); // 初始计数和最大计数都为1
        private readonly SemaphoreSlim _semaphore1 = new SemaphoreSlim(1, 1); // 初始计数和最大计数都为1
        /// <summary>
        /// 获取有任务的车可避让的Road,考虑单向 地图的创建过程
        /// </summary>
        public async Task<List<WCSCELL>> GetHaveTaskRmsEvasionRoad(Rms_vehicles rms, string otherLockedCell)
        {
            // 等待获取信号量（锁）
            await _semaphore.WaitAsync();


            try
            {
                List<WCSCELL> canGotoRoad = new();
                //当前的货位表所有货位
                var curAllCell = await cellCommonRepository.GetCell();
                //当前车表所有车
                var allRms = await rmsvehiclesRepository.GetRMSVehicleList();

                #region 找到原点可到达的所有母轨点位，可以作为避让的依据（不可达：有车，run_status_rms>0）                
                {
                    //车当前的位置
                    var origin = curAllCell.Where(a => a.cell_code == rms.current_cell).FirstOrDefault();
                    var checkOriginCell = origin;

                    for (int i = 1; i < 20; i++)
                    {
                        //向左
                        #region 特殊点位不能向左
                        bool addLeft = true;
                        //if (origin.FZ == 1)
                        //{
                        //出库一侧，部分路径不能左走
                        if (origin.f_y == 19 && (origin.f_x == 1 || origin.f_x == 2 || origin.f_x == 3))
                        {

                            addLeft = false;
                        }

                        //入库一侧，部分路径不能左走
                        //if (origin.FY == 7 && (origin.FX == 5 || origin.FX == 6 || origin.FX == 7 || origin.FX == 8 || origin.FX == 9 || origin.FX == 10 || origin.FX == 11))
                        //{
                        //    addLeft = false;
                        //}
                        //  }
                        #endregion

                        if (addLeft == true)
                        {
                            checkOriginCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_y == origin.f_y && a.f_x == (origin.f_x - i) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();//|| a.run_status_rms == null
                            if (checkOriginCell != null && allRms.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false && otherLockedCell.Contains(checkOriginCell.cell_code) == false)
                            {
                                //找到第一个可用的点，后面同一个方向还要有两个可用的点，组成三个连续可用，选择中间的一个
                                var checkSecondCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_y == origin.f_y && a.f_x == (origin.f_x - i - 1) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();//|| a.run_status_rms == null
                                var checkThirdCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_y == origin.f_y && a.f_x == (origin.f_x - i - 2) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();//|| a.run_status_rms == null

                                if (checkSecondCell != null
                                    && allRms.Where(a => a.current_cell == checkSecondCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkSecondCell.cell_code) == false
                                    && checkThirdCell != null
                                    && allRms.Where(a => a.current_cell == checkThirdCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkThirdCell.cell_code) == false)
                                {
                                    //canGotoRoad.Add(checkSecondCell);
                                    //break;
                                    //string strCellCode = "01-29-" + origin.f_z;
                                    if (checkSecondCell.cell_code_wms == null)// || checkSecondCell.cell_code == (strCellCode)
                                    {
                                        canGotoRoad.Add(checkSecondCell);
                                        break;
                                    }
                                }
                            }
                            else
                            {
                                //没有货位，或者有车，或者是另一辆车的后续，则说明后续的都不可达
                                break;
                            }
                        }
                    }
                    for (int i = 1; i < 20; i++)
                    {
                        //向右
                        checkOriginCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_y == origin.f_y && a.f_x == (origin.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                        if (checkOriginCell != null && allRms.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false && otherLockedCell.Contains(checkOriginCell.cell_code) == false)
                        {
                            //找到第一个可用的点，后面同一个方向还要有两个可用的点，组成三个连续可用，选择中间的一个
                            var checkSecondCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_y == origin.f_y && a.f_x == (origin.f_x + i + 1) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                            var checkThirdCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_y == origin.f_y && a.f_x == (origin.f_x + i + 2) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();

                            if (checkSecondCell != null
                                && allRms.Where(a => a.current_cell == checkSecondCell.cell_code).Any() == false
                                && otherLockedCell.Contains(checkSecondCell.cell_code) == false
                                && checkThirdCell != null
                                && allRms.Where(a => a.current_cell == checkThirdCell.cell_code).Any() == false
                                && otherLockedCell.Contains(checkThirdCell.cell_code) == false)
                            {
                                //canGotoRoad.Add(checkSecondCell);
                                //break;
                                if (checkSecondCell.cell_code_wms == null)//|| checkSecondCell.cell_code == ("01-29-11")
                                {
                                    canGotoRoad.Add(checkSecondCell);
                                    break;
                                }
                            }
                        }
                        else
                        {
                            //没有货位，或者有车，则说明后续的都不可达
                            break;
                        }
                    }
                    for (int i = 1; i < 10; i++)
                    {
                        //向下
                        #region 特殊点位不能向上
                        bool addUp = true;
                        // if (origin.FZ == 1)
                        {
                            //出库一侧，部分路径不能往上走
                            //if (origin.f_x == 31 && (origin.f_y == 7 || origin.f_y == 8 ))
                            //{

                            //    addUp = false;
                            //}
                            //if (origin.FX == 4 && origin.FY == 6)
                            //{
                            //    addUp = false;
                            //}

                        }
                        #endregion
                        if (addUp == true)
                        {
                            checkOriginCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y + i) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                            if (checkOriginCell != null && allRms.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false && otherLockedCell.Contains(checkOriginCell.cell_code) == false)
                            {
                                //if (checkOriginCell.FX < 11 && (checkOriginCell.FY == 7 || checkOriginCell.FY == 6))
                                //{
                                //    //入库口附近，两条主轨，可以不用考虑三个点，可避让即可
                                //    canGotoRoad.Add(checkOriginCell);
                                //    break;
                                //}
                                //else
                                //{
                                //找到第一个可用的点，后面同一个方向还要有两个可用的点，组成三个连续可用，选择中间的一个
                                var checkSecondCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y + i + 1) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                                var checkThirdCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y + i + 2) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();

                                if (checkSecondCell != null
                                    && allRms.Where(a => a.current_cell == checkSecondCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkSecondCell.cell_code) == false
                                    && checkThirdCell != null
                                    && allRms.Where(a => a.current_cell == checkThirdCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkThirdCell.cell_code) == false)
                                {
                                    //canGotoRoad.Add(checkSecondCell);
                                    //break;
                                    if (checkSecondCell.cell_code_wms == null)//|| checkSecondCell.CellCode == ("01-29-11")
                                    {
                                        canGotoRoad.Add(checkSecondCell);
                                        break;
                                    }
                                }
                                //}
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                    }
                    for (int i = 1; i < 10; i++)
                    {
                        //向上
                        #region 特殊点位不能向上
                        bool addDown = true;
                        //if (origin.FX == 4 && origin.FY == 7)
                        //{
                        //    addDown = false;
                        //}

                        //if (origin.FX == 6 && origin.FY == 7)
                        //{
                        //    addDown = false;
                        //}
                        #endregion
                        if (addDown == true)
                        {
                            checkOriginCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y - i) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                            if (checkOriginCell != null && allRms.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false && otherLockedCell.Contains(checkOriginCell.cell_code) == false)
                            {
                                //if (checkOriginCell.f_x < 11 && (checkOriginCell.f_y == 6 || checkOriginCell.f_y == 7))
                                //{
                                //    //入库口附近，两条主轨，可以不用考虑三个点，可避让即可
                                //    //canGotoRoad.Add(checkOriginCell);
                                //    //break;
                                //    if (checkOriginCell.cell_code_wms == null)
                                //    {
                                //        canGotoRoad.Add(checkOriginCell);
                                //        break;
                                //    }
                                //}
                                //else
                                //{
                                //找到第一个可用的点，后面同一个方向还要有两个可用的点，组成三个连续可用，选择中间的一个
                                var checkSecondCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y - i - 1) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                var checkThirdCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y - i - 2) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();

                                if (checkSecondCell != null
                                    && allRms.Where(a => a.current_cell == checkSecondCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkSecondCell.cell_code) == false
                                    && checkThirdCell != null
                                    && allRms.Where(a => a.current_cell == checkThirdCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkThirdCell.cell_code) == false)
                                {
                                    //canGotoRoad.Add(checkSecondCell);
                                    //break;
                                    if (checkSecondCell.cell_code_wms == null)// || checkSecondCell.CellCode == ("01-29-11")
                                    {
                                        canGotoRoad.Add(checkSecondCell);
                                        break;
                                    }
                                }
                                // }
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                    }



                }
                canGotoRoad.RemoveAll(a => a.cell_type == -1);    //去掉非法的点

                return canGotoRoad;
                #endregion
            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "GetHaveTaskRmsEvasionRoad****方法异常:"+ex.Message);
                return null;
            }
            finally
            {
                // 释放信号量（锁），确保无论是否发生异常都会释放
                _semaphore.Release();

            }
           





        }


        /// <summary>
        /// 获取有任务的车可避让的Road,考虑单向 Kevin
        /// </summary>
        public async Task<List<WCSCELL>> GetHaveTaskRmsEvasionRoad22222(Rms_vehicles rms, string otherLockedCell)
        {
            // 等待获取信号量（锁）
            await _semaphore1.WaitAsync();
            try
            {
                List<WCSCELL> canGotoRoad = new();
                var curAllCell = await cellCommonRepository.GetCell();
                var allRms = await rmsvehiclesRepository.GetRMSVehicleList();

                #region 找到原点可到达的所有母轨点位，可以作为避让的依据（不可达：有车，run_status_rms>0）                
                {
                    WCSCELL origin = curAllCell.Where(a => a.cell_code == rms.current_cell).FirstOrDefault();
                    var checkOriginCell = origin;

                    for (int i = 1; i < 20; i++)
                    {
                        //向左
                        #region 特殊点位不能向左
                        bool addLeft = true;
                        //if (origin.FZ == 1)
                        //{
                        //    //出库一侧，部分路径不能左走
                        //    if (origin.FY == 19 && (origin.FX == 26 || origin.FX == 27 || origin.FX == 28 || origin.FX == 29 || origin.FX == 30 || origin.FX == 31))
                        //    {

                        //        addLeft = false;
                        //    }
                        //}
                        #endregion

                        if (addLeft == true)
                        {
                            checkOriginCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_y == origin.f_y && a.f_x == (origin.f_x - i) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                            if (checkOriginCell != null && allRms.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                            {
                                if (otherLockedCell.Contains(checkOriginCell.cell_code) == false)
                                {
                                    //母轨不需要连续三个点
                                    canGotoRoad.Add(checkOriginCell);
                                    break;

                                }
                                else
                                {

                                    //检测的点在另一辆车的后续路径上，则检测一下上/下的点
                                    var checkOriginCell_Up_One = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y + 1) && a.cell_type == 10 && a.cell_status_rms == 0 ).FirstOrDefault();
                                    var checkOriginCell_Up_Two = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y + 2) && a.cell_type == 10 && a.cell_status_rms == 0 ).FirstOrDefault();
                                    var checkOriginCell_Up_Three = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y + 3) && a.cell_type == 10 && a.cell_status_rms == 0 ).FirstOrDefault();
                                    if (checkOriginCell_Up_One != null
                                        && allRms.Where(a => a.current_cell == checkOriginCell_Up_One.cell_code).Any() == false
                                        && otherLockedCell.Contains(checkOriginCell_Up_One.cell_code) == false
                                        && checkOriginCell_Up_Two != null
                                        && allRms.Where(a => a.current_cell == checkOriginCell_Up_Two.cell_code).Any() == false
                                        && otherLockedCell.Contains(checkOriginCell_Up_Two.cell_code) == false
                                        && checkOriginCell_Up_Three != null
                                        && allRms.Where(a => a.current_cell == checkOriginCell_Up_Three.cell_code).Any() == false
                                        && otherLockedCell.Contains(checkOriginCell_Up_Three.cell_code) == false)
                                    {
                                        if (string.IsNullOrEmpty(checkOriginCell_Up_Two.cell_code_wms) )//|| checkOriginCell_Up_Two.CellCode == ("01-29-11")
                                        {
                                            canGotoRoad.Add(checkOriginCell_Up_Two);
                                            break;
                                        }

                                    }
                                    var checkOriginCell_Down_One = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y - 1) && a.cell_type == 10 && (a.run_status_rms == 0 || a.run_status_rms == null)).FirstOrDefault();
                                    var checkOriginCell_Down_Two = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y - 2) && a.cell_type == 10 && (a.run_status_rms == 0 || a.run_status_rms == null)).FirstOrDefault();
                                    var checkOriginCell_Down_Three = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y - 3) && a.cell_type == 10 && (a.run_status_rms == 0 || a.run_status_rms == null)).FirstOrDefault();
                                    if (checkOriginCell_Down_One != null
                                        && allRms.Where(a => a.current_cell == checkOriginCell_Down_One.cell_code).Any() == false
                                        && otherLockedCell.Contains(checkOriginCell_Down_One.cell_code) == false
                                        && checkOriginCell_Down_Two != null
                                        && allRms.Where(a => a.current_cell == checkOriginCell_Down_Two.cell_code).Any() == false
                                        && otherLockedCell.Contains(checkOriginCell_Down_Two.cell_code) == false
                                        && checkOriginCell_Down_Three != null
                                        && allRms.Where(a => a.current_cell == checkOriginCell_Down_Three.cell_code).Any() == false
                                        && otherLockedCell.Contains(checkOriginCell_Down_Three.cell_code) == false)
                                    {

                                        if (string.IsNullOrEmpty(checkOriginCell_Down_Two.cell_code_wms) )//|| checkOriginCell_Down_Two.CellCode == ("01-29-11")
                                        {
                                            canGotoRoad.Add(checkOriginCell_Down_Two);
                                            break;
                                        }
                                    }

                                }
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                    }
                    for (int i = 1; i < 20; i++)
                    {
                        //向右
                        checkOriginCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_y == origin.f_y && a.f_x == (origin.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                        if (checkOriginCell != null && allRms.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                        {
                            if (otherLockedCell.Contains(checkOriginCell.cell_code) == false)
                            {
                                //母轨不需要连续三个点
                                canGotoRoad.Add(checkOriginCell);
                                break;

                            }
                            else
                            {
                                // if (checkOriginCell.FX != 26)

                                //检测的点在另一辆车的后续路径上，则检测一下上/下的点
                                var checkOriginCell_Up_One = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y + 1) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                var checkOriginCell_Up_Two = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y + 2) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                var checkOriginCell_Up_Three = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y + 3) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                if (checkOriginCell_Up_One != null
                                    && allRms.Where(a => a.current_cell == checkOriginCell_Up_One.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkOriginCell_Up_One.cell_code) == false
                                    && checkOriginCell_Up_Two != null
                                    && allRms.Where(a => a.current_cell == checkOriginCell_Up_Two.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkOriginCell_Up_Two.cell_code) == false
                                    && checkOriginCell_Up_Three != null
                                    && allRms.Where(a => a.current_cell == checkOriginCell_Up_Three.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkOriginCell_Up_Three.cell_code) == false)
                                {
                                    if (string.IsNullOrEmpty(checkOriginCell_Up_Two.cell_code_wms))//|| checkOriginCell_Up_Two.CellCode == ("01-29-11")
                                    {
                                        canGotoRoad.Add(checkOriginCell_Up_Two);
                                        break;
                                    }
                                }
                                var checkOriginCell_Down_One = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y - 1) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                var checkOriginCell_Down_Two = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y - 2) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                var checkOriginCell_Down_Three = curAllCell.Where(a => a.f_z == checkOriginCell.f_z && a.f_x == checkOriginCell.f_x && a.f_y == (checkOriginCell.f_y - 3) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                if (checkOriginCell_Down_One != null
                                    && allRms.Where(a => a.current_cell == checkOriginCell_Down_One.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkOriginCell_Down_One.cell_code) == false
                                    && checkOriginCell_Down_Two != null
                                    && allRms.Where(a => a.current_cell == checkOriginCell_Down_Two.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkOriginCell_Down_Two.cell_code) == false
                                    && checkOriginCell_Down_Three != null
                                    && allRms.Where(a => a.current_cell == checkOriginCell_Down_Three.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkOriginCell_Down_Three.cell_code) == false)
                                {
                                    if (string.IsNullOrEmpty(checkOriginCell_Down_Two.cell_code_wms))//|| checkOriginCell_Down_Two.CellCode == ("01-29-11")
                                    {
                                        canGotoRoad.Add(checkOriginCell_Down_Two);
                                        break;
                                    }
                                }
                            }

                        }
                        else
                        {
                            //没有货位，或者有车，则说明后续的都不可达
                            break;
                        }
                    }
                    for (int i = 1; i < 10; i++)
                    {
                        //向下
                        #region 特殊点位不能向下
                        bool addUp = true;
                        //if (origin.FZ == 1)
                        //{
                        //    //出库一侧，部分路径不能往上走
                        //    if (origin.FX == 31 && (origin.FY == 7 || origin.FY == 8 || origin.FY == 9 || origin.FY == 10))
                        //    {

                        //        addUp = false;
                        //    }
                        //    if (origin.FX == 4 && origin.FY == 6)
                        //    {
                        //        addUp = false;
                        //    }

                        //    if (origin.FX == 6 && origin.FY == 6)
                        //    {
                        //        addUp = false;
                        //    }
                        //    if (origin.FX == 5 && origin.FY == 7)
                        //    {
                        //        addUp = false;
                        //    }
                        //    if (origin.FX == 1 && origin.FY == 7)
                        //    {
                        //        addUp = false;
                        //    }
                        //    if (origin.FX == 26 && origin.FY == 11)
                        //    {
                        //        addUp = false;
                        //    }
                        //    if (origin.FX == 31 && origin.FY == 11)
                        //    {
                        //        addUp = false;
                        //    }
                        //}
                        #endregion
                        if (addUp == true)
                        {
                            checkOriginCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                            if (checkOriginCell != null && allRms.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false && otherLockedCell.Contains(checkOriginCell.cell_code) == false)
                            {
                                //if (checkOriginCell.FX < 11 && (checkOriginCell.FY == 7 || checkOriginCell.FY == 6))
                                //{
                                //    //入库口附近，两条主轨，可以不用考虑三个点，可避让即可
                                //    canGotoRoad.Add(checkOriginCell);
                                //    break;
                                //}
                                //else
                                //{
                                //找到第一个可用的点，后面同一个方向还要有两个可用的点，组成三个连续可用，选择中间的一个
                                var checkSecondCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y + i + 1) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                var checkThirdCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y + i + 2) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();

                                if (checkSecondCell != null
                                    && allRms.Where(a => a.current_cell == checkSecondCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkSecondCell.cell_code) == false
                                    && checkThirdCell != null
                                    && allRms.Where(a => a.current_cell == checkThirdCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkThirdCell.cell_code) == false)
                                {

                                    if (string.IsNullOrEmpty(checkSecondCell.cell_code_wms) )//|| checkSecondCell.CellCode == ("01-29-11")
                                    {
                                        canGotoRoad.Add(checkSecondCell);
                                        break;
                                    }
                                }
                                //}
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                    }
                    for (int i = 1; i < 10; i++)
                    {
                        //向上
                        #region 特殊点位不能向上
                        bool addDown = true;
                        //if (origin.FX == 4 && origin.FY == 7)
                        //{
                        //    addDown = false;
                        //}

                        //if (origin.FX == 6 && origin.FY == 7)
                        //{
                        //    addDown = false;
                        //}
                        #endregion
                        if (addDown == true)
                        {
                            checkOriginCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y - i) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                            if (checkOriginCell != null && allRms.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false && otherLockedCell.Contains(checkOriginCell.cell_code) == false)
                            {
                                //if (checkOriginCell.FX < 11 && (checkOriginCell.FY == 6 || checkOriginCell.FY == 7))
                                //{
                                //    //入库口附近，两条主轨，可以不用考虑三个点，可避让即可
                                //    canGotoRoad.Add(checkOriginCell);
                                //    break;
                                //}
                                //else
                                //{
                                //找到第一个可用的点，后面同一个方向还要有两个可用的点，组成三个连续可用，选择中间的一个
                                var checkSecondCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y - i - 1) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();
                                var checkThirdCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == origin.f_x && a.f_y == (origin.f_y - i - 2) && a.cell_type == 10 && a.run_status_rms == 0 ).FirstOrDefault();

                                if (checkSecondCell != null
                                    && allRms.Where(a => a.current_cell == checkSecondCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkSecondCell.cell_code) == false
                                    && checkThirdCell != null
                                    && allRms.Where(a => a.current_cell == checkThirdCell.cell_code).Any() == false
                                    && otherLockedCell.Contains(checkThirdCell.cell_code) == false)
                                {

                                    if (string.IsNullOrEmpty(checkSecondCell.cell_code_wms))//|| checkSecondCell.CellCode == ("01-29-11")
                                    {
                                        canGotoRoad.Add(checkSecondCell);
                                        break;
                                    }
                                }
                                //  }
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                    }



                }
                canGotoRoad.RemoveAll(a => a.cell_type == -1); //去掉非法的点


                return canGotoRoad;
                #endregion
            }
            catch (Exception)
            {

                throw;
            }
            finally
            {
                // 释放信号量（锁），确保无论是否发生异常都会释放
                _semaphore1.Release();

            }
            
        }


       
        /// <summary>
        /// 一点算法  多锁一点 X 和Y 方向 多锁定一个点
        /// 获取线段的所有点,终点再多加一个点（有方向的，始终是从起点到终点）  （注释多加一个点这个思路  之前是担心车走过）
        /// 预留了多加一个点的功能 担心后续车走过  但是预留的点这功能要是启用就要考虑地图 加锁 多锁定区域 影响别的地方选车
        /// directXAnotherOne = true,X 方向多加一个点
        /// directYAnotherOne = true,Y 方向多加一个点
        /// 
        /// </summary>
        public List<Node> GetLineAllNodes(Node start, Node end, bool directXAnotherOne = true, bool directYAnotherOne = true)
        {
            List<Node> allNodes = new();
            int x, y;

            if (start.X == end.X)
            {
                if (start.Y <= end.Y)
                {
                    for (int i = start.Y; i <= end.Y; i++)
                    {
                        x = start.X;
                        y = i;
                        allNodes.Add(new Node(x, y));
                    }
                    //对应方向多增加一个点位  Y 列方向 是向右的
                    if (directYAnotherOne == true)
                    {
                        //终点的外侧多锁定一个位置，不需要考虑超出地图，在真正添加的时候，会判断这个点是否存在
                        allNodes.Add(new Node(start.X, end.Y + 1));
                    }
                }
                else
                {
                    for (int i = start.Y; i >= end.Y; i--)
                    {
                        x = start.X;
                        y = i;
                        allNodes.Add(new Node(x, y));
                    }

                    if (directYAnotherOne == true)
                    {
                        //终点的外侧多锁定一个位置，不需要考虑超出地图，在真正添加的时候，会判断这个点是否存在
                        allNodes.Add(new Node(start.X, end.Y - 1));
                    }
                }
            }
            else if (start.Y == end.Y)
            {
                if (start.X <= end.X)
                {
                    for (int i = start.X; i <= end.X; i++)
                    {
                        x = i;
                        y = start.Y;
                        allNodes.Add(new Node(x, y));
                    }
                    if (directXAnotherOne == true)
                    {
                        //终点的外侧多锁定一个位置，不需要考虑超出地图，在真正添加的时候，会判断这个点是否存在
                        allNodes.Add(new Node(end.X + 1, start.Y));
                    }
                }
                else
                {
                    for (int i = start.X; i >= end.X; i--)
                    {
                        x = i;
                        y = start.Y;
                        allNodes.Add(new Node(x, y));
                    }
                    if (directXAnotherOne == true)
                    {
                        //终点的外侧多锁定一个位置，不需要考虑超出地图，在真正添加的时候，会判断这个点是否存在
                        allNodes.Add(new Node(end.X - 1, start.Y));
                    }
                }
            }
            return allNodes;
        }

        /// <summary>
        /// 多锁定一个起点
        /// </summary>
        /// <param name="start"></param>
        /// <param name="end"></param>
        /// <returns></returns>
        public Node CalculateStartOuterNode(Node start, Node end)
        {
            if (start.X == end.X) // 垂直移动
            {
                if (start.Y < end.Y) // 向下移动
                    return new Node(start.X, start.Y - 1); // 起点上方一点
                else // 向上移动
                    return new Node(start.X, start.Y + 1); // 起点下方一点
            }
            else if (start.Y == end.Y) // 水平移动
            {
                if (start.X < end.X) // 向右移动
                    return new Node(start.X - 1, start.Y); // 起点左侧一点
                else // 向左移动
                    return new Node(start.X + 1, start.Y); // 起点右侧一点
            }

            // 默认情况，返回起点本身（虽然这不应该发生）
            return start;
        }




        /// <summary>
        /// 多锁定一个起点
        /// </summary>
        /// <param name="start"></param>
        /// <param name="end"></param>
        /// <param name="directXAnotherOne"></param>
        /// <param name="directYAnotherOne"></param>
        /// <returns></returns>
        public List<Node> GetLineAllNodesForward(Node start, Node end, bool directXAnotherOne = true, bool directYAnotherOne = true)
        {
            List<Node> allNodes = new();
            int x, y;

            if (start.X == end.X)
            {
                if (start.Y <= end.Y)
                {
                    // 先在起点外侧添加一个节点
                    if (directYAnotherOne == true)
                    {
                        allNodes.Add(new Node(start.X, start.Y - 1));
                    }

                    for (int i = start.Y; i <= end.Y; i++)
                    {
                        x = start.X;
                        y = i;
                        allNodes.Add(new Node(x, y));
                    }
                }
                else
                {
                    // 先在起点外侧添加一个节点
                    if (directYAnotherOne == true)
                    {
                        allNodes.Add(new Node(start.X, start.Y + 1));
                    }

                    for (int i = start.Y; i >= end.Y; i--)
                    {
                        x = start.X;
                        y = i;
                        allNodes.Add(new Node(x, y));
                    }
                }
            }
            else if (start.Y == end.Y)
            {
                if (start.X <= end.X)
                {
                    // 先在起点外侧添加一个节点
                    if (directXAnotherOne == true)
                    {
                        allNodes.Add(new Node(start.X - 1, start.Y));
                    }

                    for (int i = start.X; i <= end.X; i++)
                    {
                        x = i;
                        y = start.Y;
                        allNodes.Add(new Node(x, y));
                    }
                }
                else
                {
                    // 先在起点外侧添加一个节点
                    if (directXAnotherOne == true)
                    {
                        allNodes.Add(new Node(start.X + 1, start.Y));
                    }

                    for (int i = start.X; i >= end.X; i--)
                    {
                        x = i;
                        y = start.Y;
                        allNodes.Add(new Node(x, y));
                    }
                }
            }
            return allNodes;
        }


        /// <summary>
        /// Update  KUn 5.0 请求车当前指令段上下文（非task 去货点，是运动点）
        /// </summary>
        public sealed class BrPointRequestContext
        {
            /// <summary>
            /// 发起避让车的当前位置
            /// </summary>
            public string ConflictCellCode { get; set; }

            /// <summary>
            /// 发起避让车的起点位置
            /// </summary>
            public string RequestInstrStartCell { get; set; }

            /// <summary>
            /// 发起避让车的终点位置
            /// </summary>
            public string RequestInstrEndCell { get; set; }


            /// <summary>
            /// 发起避让车要锁定的货位
            /// </summary>
            public string RequestLockedCell { get; set; }

        }

        /// <summary>
        /// Update  KUn 5.0 避让选点结果 返回
        /// </summary>
        public sealed class BrPointSelectResult
        {
            public WCSCELL EndCell { get; init; }

            public List<Node> Route { get; init; }

            public double Score { get; init; } 
        }




        public async Task<BrPointSelectResult> SelectBestBrCellAsync(
            WCSCELL statrNode,
            IList<WCSCELL> candidates,
            int vehicleId,
            int layer,
            BrPointRequestContext requestContext = null,
            int preferredMaxSteps = 20
            )
        {
            if (CalculateStartOuterNode == null || candidates == null || candidates.Count == 0)
            {
                return null;
            }
            var locker = await getCoefficient(layer);

            //Update KUn 5.1 选点多算法算路时间长 优化
           var brCount =  commonOption.GetDictValue("避让点选取个数");
            int maxEvaluateCount = Convert.ToInt32(brCount);
            //const int maxEvaluateCount = 8;
            var orderedCandidates = candidates.Where(c => c != null).OrderBy(c => Math.Abs(c.f_x - statrNode.f_x) + Math.Abs(c.f_y - statrNode.f_y))
                .Take(maxEvaluateCount).ToList();


            var evaluated = new List<(WCSCELL candidate, List<Node> route, int zoneHeat)>();
            //Update KUn 6.0 当前 货位优化
            var allNode = await cellCommonRepository.GetAllCurCell(statrNode.f_z);
            foreach (var candidate in orderedCandidates)
            {
                var routeNode = await GetBRRouteNodeAsync(statrNode,candidate,vehicleId,locker,allNode);
                if (routeNode == null || routeNode.Count ==0)
                {
                    continue;
                }
                int zoneHeat = SumBrZoneHeat(candidate,locker,layer);
                evaluated.Add((candidate,routeNode,zoneHeat));
            }
            if (evaluated.Count ==0)
            {
                return null;
            }

            //Update KUn 5.1 本批候选里最低区域热度，用于相对比较（就近前提下倾向更不热）
            int minZoneHeat = evaluated.Min(x=>x.zoneHeat);

            //Update KUn 5.1 优先在步数<preferredMaxSteps>的候选里面择优，避免退太远

            BrPointSelectResult bestUnderMaxSteps = null;
            BrPointSelectResult bestOverall = null;

            //Update KUn 5.1 优先在步数<preferredMaxSteps>的候选里面择优，避免退太远
            foreach (var (candidate,routeNode,zoneHeat) in evaluated)
            {
                double score = ScoreBrCandidate(statrNode, candidate, routeNode, locker, layer, requestContext, preferredMaxSteps,zoneHeat,minZoneHeat);

              var   current = new BrPointSelectResult
                {
                    EndCell = candidate,
                    Route = routeNode,
                    Score = score
                };
                if (routeNode.Count < preferredMaxSteps)
                {
                    if (bestUnderMaxSteps ==null ||score <bestUnderMaxSteps.Score)
                    {
                        bestUnderMaxSteps = current;
                    }

                }

                if (bestOverall ==null ||score< bestOverall.Score)
                {
                    bestOverall = current;
                }
            }

            var best = bestUnderMaxSteps ?? bestOverall;

            if (best != null)
            {
                int bestHeat = SumBrZoneHeat(best.EndCell,locker,layer);
                _logger.LogInformation(1, "SelectBestBrCell **** Update KUn 5.1 ****选中避让点{EndCell} 路径步数={Steps}区域热度={Heat} Score ={Score} 评估= {EvalCount}/{Total} Instr = {InstrStart}->{InstrEnd}",
                    best.EndCell.cell_code,
                    best.Route?.Count??0,
                    bestHeat,
                    best.Score,
                    orderedCandidates.Count,
                    candidates.Count,
                    requestContext?.RequestInstrStartCell ?? "-",
                    requestContext?.RequestInstrEndCell ?? "-");
            }


            return best;


            //BrPointSelectResult best = null;

            //foreach (var candidate in candidates)
            //{
            //    if (candidate == null)
            //    {
            //        continue;
            //    }

            //    var routeNode = await GetBRRouteNodeAsync(statrNode, candidate, vehicleId, locker);

            //    if (routeNode == null || routeNode.Count == 0)
            //    {
            //        continue;
            //    }
            //    double score = ScoreBrCandidate(candidate, routeNode, locker, layer, requestContext, preferredMaxSteps);
            //    if (best == null || score < best.Score)
            //    {
            //        best = new BrPointSelectResult
            //        {
            //            EndCell = candidate,
            //            Route = routeNode,
            //            Score = score
            //        };
            //    }
            //}

            //if (best != null)
            //{
            //    _logger.LogInformation(1, "SelectBestBrCell **** Update KUn 5.0 ****选中避让点{EndCell} Score ={Score} 候选数= {Count} Instr = {InstrStart}->{InstrEnd}",
            //        best.EndCell.cell_code,
            //        best.Score,
            //        candidates.Count,
            //        requestContext?.RequestInstrStartCell ?? "-",
            //        requestContext?.RequestInstrEndCell ?? "-");
            //}


            //return best;
        }


        //private double ScoreBrCandidate(
        //    WCSCELL candidate,
        //    List<Node> routeNode,
        //    Dictionary<string, int> locker,
        //    int layer,
        //    BrPointRequestContext requestContext,
        //    int preferredMaxSteps
        //    )
        //{
        //    int pathSteps = routeNode.Count;
        //    int pathCongestion = SumBrRouteLockerWeight(routeNode, locker, layer);
        //    int zoneHeat = SumBrZoneHeat(candidate, locker, layer);
        //    int conflictDist = CalcBrManhattanDistance(candidate, requestContext?.ConflictCellCode);

        //    //pathSteps 路长 +1 pathCongestion +2沿途权重格子  zoneHeat +3 终点附近热 conflictDist 离挡路点略远 
        //    double score = pathSteps + pathCongestion * 2.0
        //                   + zoneHeat * 3.0
        //                   - conflictDist * 0.5;
        //    //太远惩罚 +100
        //    //相向 +200
        //    // locked 重叠 +15  货位  cell type -5
        //    if (pathSteps >= preferredMaxSteps)
        //    {
        //        score += 100;
        //    }
        //    if (requestContext != null && !string.IsNullOrWhiteSpace(requestContext.RequestInstrStartCell) && !string.IsNullOrWhiteSpace(requestContext.RequestInstrEndCell))
        //    {
        //        if (BrRouteHasHeadOnWithRequest(routeNode, requestContext.RequestInstrStartCell, requestContext.RequestInstrEndCell))
        //        {
        //            score += 200;
        //        }
        //    }

        //    score += CountBrRouteLockedOverlap(routeNode, requestContext.RequestLockedCell, layer) * 15;
        //    if (candidate.cell_type == 1)
        //    {
        //        score -= 5;
        //    }

        //    return score;
        //}
        private double ScoreBrCandidate(
         WCSCELL startNode,
         WCSCELL candidate,
         List<Node> routeNode,
         Dictionary<string, int> locker,
         int layer,
         BrPointRequestContext requestContext,
         int preferredMaxSteps,
         int zoneHeat,
         int minZoneHeatInBatch
         )
        {
            int pathSteps = routeNode.Count;
            int pathCongestion = SumBrRouteLockerWeight(routeNode, locker, layer);

            int retreatDist = Math.Abs(candidate.f_x - startNode.f_x) + Math.Abs(candidate.f_y - startNode.f_y);

            //Update KUn 5.1 相对热度 ：同批候选里更热的多扣分，在就近范围内优先分配到不热区域
            int relativeHeat = zoneHeat - minZoneHeatInBatch;

            int conflictDist = CalcBrManhattanDistance(candidate, requestContext?.ConflictCellCode);

            //pathSteps 路长 +1 pathCongestion +2沿途权重格子  zoneHeat +3 终点附近热 conflictDist 离挡路点略远 
            //Update KUn 5.1  
            double score = pathSteps * 2.0
                          + pathCongestion * 2.0
                           + zoneHeat * 1.0
                           +relativeHeat *4.0
                           +retreatDist * 2.0
                           - conflictDist * 0.5;
            //太远惩罚 +100
            //相向 +200
            // locked 重叠 +15  货位  cell type -5

            //Update KUn 5.1 
            const int accepttableRetreatDist = 15;
            if (retreatDist > accepttableRetreatDist)
            {
                score += (retreatDist - accepttableRetreatDist) * 4.0;
            }
            if (pathSteps >= preferredMaxSteps)
            {
                score += 200;
            }


            if (requestContext != null && !string.IsNullOrWhiteSpace(requestContext.RequestInstrStartCell) && !string.IsNullOrWhiteSpace(requestContext.RequestInstrEndCell))
            {
                if (BrRouteHasHeadOnWithRequest(routeNode, requestContext.RequestInstrStartCell, requestContext.RequestInstrEndCell))
                {
                    score += 200;
                }
            }
            if (!string.IsNullOrWhiteSpace(requestContext?.RequestLockedCell))
            {
                score += CountBrRouteLockedOverlap(routeNode, requestContext.RequestLockedCell, layer) * 15;
            }
           
            if (candidate.cell_type == 1)
            {
                score -= 5;
            }

            return score;
        }


        private static int CountBrRouteLockedOverlap(List<Node> route, string lockedCellStr, int layer)
        {
            if (string.IsNullOrEmpty(lockedCellStr) || route == null)
            {
                return 0;
            }
            var locked = lockedCellStr.Split(';', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int count = 0;
            foreach (var node in route)
            {
                string code = $"{layer:D2}-{node.X:D2}-{node.Y:D2}";
                if (locked.Contains(code))
                {
                    count++;
                }
            }
            return count;
        }







        private bool BrRouteHasHeadOnWithRequest(List<Node> route, string requestStartCell, string requestEndCell)
        {
            if (route == null || route.Count < 2)
            {
                return false;
            }
            if (!TryParseBrCellCode(requestStartCell, out int rsx, out int rsy) || !TryParseBrCellCode(requestEndCell, out int rex, out int rey))
            {
                return false;
            }

            Direction requestDir = GetDirection(rsx, rsy, rex, rey);

            if (requestDir == Direction.None)
            {
                return false;
            }

            for (int i = 0; i < route.Count - 1; i++)
            {
                Direction segDir = GetDirection(route[i].X, route[i].Y, route[i + 1].X, route[i + 1].Y);
                if (segDir == Direction.None)
                {
                    continue;
                }
                if (!IsBrOppositeDirection(requestDir, segDir))
                {
                    continue;
                }
                bool sameHorizontal = requestDir is Direction.Left or Direction.Right && segDir is Direction.Left or Direction.Right && rsy == rey && rsy == route[i].Y
                    && rsx == route[i + 1].Y;
                bool sameVertical = requestDir is Direction.Up or Direction.Down && segDir is Direction.Up or Direction.Down && rsx == rex && rsy == route[i].X
                    && rsx == route[i + 1].X;

                if (sameHorizontal || sameVertical)
                {
                    return true;
                }
            }
            return false;

        }

        private static bool IsBrOppositeDirection(Direction a, Direction b) => (a, b) switch
        {
            (Direction.Left, Direction.Right) => true,
            (Direction.Right, Direction.Left) => true,
            (Direction.Up, Direction.Down) => true,
            (Direction.Down, Direction.Up) => true,
            _ => false
        };

        /// <summary>
        ///Update KUn 5.0  取出权重值
        /// </summary>
        /// <param name="locker"></param>
        /// <param name="layer"></param>
        /// <param name="x"></param>
        /// <param name="y"></param>
        /// <returns></returns>
        private static int GetBrLockerWeight(Dictionary<string, int> locker, int layer, int x, int y)
        {
            string code = $"{layer:D2}-{x:D2}-{y:D2}";
            return locker.TryGetValue(code, out int weight) ? weight : 0;
        }




        private static int SumBrRouteLockerWeight(List<Node> route, Dictionary<string, int> loker, int layer)
        {
            if (loker == null || loker.Count == 0 || route == null)
            {
                return 0;
            }
            int sum = 0;
            foreach (var node in route)
            {
                sum += GetBrLockerWeight(loker, layer, node.X, node.Y);
            }
            return sum;
        }


        private static int SumBrZoneHeat(WCSCELL candidate, Dictionary<string, int> locker, int layer)
        {
            if (locker == null || locker.Count == 0 || candidate == null)
            {
                return 0;
            }
            int sum = 0;
            for (int dx = -2; dx <= 2; dx++)
            {
                for (int dy = -2; dy <= 2; dy++)
                {
                    sum += GetBrLockerWeight(locker, layer, candidate.f_x + dx, candidate.f_y + dy);
                }

            }
            return sum;
        }



        private static int CalcBrManhattanDistance(WCSCELL candidate, string conflictCellCode)
        {
            if (candidate == null || string.IsNullOrEmpty(conflictCellCode))
            {
                return 0;
            }

            if (!TryParseBrCellCode(conflictCellCode, out int cx, out int cy))
            {
                return 0;
            }
            return Math.Abs(candidate.f_x - cx) + Math.Abs(candidate.f_y - cy);
        }



        private static bool TryParseBrCellCode(string cellCode, out int x, out int y)
        {
            x = 0; y = 0;
            if (string.IsNullOrEmpty(cellCode))
            {
                return false;
            }

            var parts = cellCode.Split('-');
            if (parts.Length < 3)
            {
                return false;
            }
            return int.TryParse(parts[1], out x) && int.TryParse(parts[2], out y);
        }

        public async Task<List<List<Node>>> GetBRRouteNodesBatchAsync
            (WCSCELL start, IReadOnlyList<WCSCELL> ends, int intVehicleNo, Dictionary<string, int> locker)
        {
            if (start == null || ends ==null || ends.Count ==0)
            {
                return new List<List<Node>>();
            }
            await BRRouteNodeAsync.WaitAsync();
            try
            {
                //var allNode = (await cellCommonRepository.GetAllCurCell(start.f_z)).ToList();
                var allNode = commonOption.allCell.Where(x=>x.f_z == start.f_z).ToList();
                var noRmsCell = await BuildBrNoRmsCellAsync(start, intVehicleNo, allNode);
                if (locker == null)
                {
                    locker = await getCoefficient(start.f_z);
                }
                var results = new List<List<Node>>(ends.Count);
                foreach (var end in ends)
                {
                    if (end == null)
                    {
                        results.Add(null);
                        continue;
                    }
                    results.Add(await RunBRRouteOnPrepareMapAsybc(start, end, allNode, noRmsCell, locker));
                }
                return results;
            }
            catch (Exception ex)
            {

                throw;
            }
            finally
            {
                BRRouteNodeAsync.Release();
            }
        }

        private async Task<List<Node>> RunBRRouteOnPrepareMapAsybc(WCSCELL start,WCSCELL end,List<WCSCELL> allNode,List<WCSCELL> noRmsCell,
            Dictionary<string,int> locker)
        {
            var emptyCar = true;
            await astart.MakeMappNodeState(allNode,start.cell_code,end.cell_code,emptyCar,noRmsCell,false);
            await astart.MakeMappNodeEdge(allNode,start.cell_code,end.cell_code,emptyCar);
            astart.GeneralNodeListAndEdge();
            return astart.GetUsefulRouteNode(start.cell_code,end.cell_code,emptyCar,locker,out _);
        
        }



        private async Task<List<WCSCELL>> BuildBrNoRmsCellAsync(WCSCELL  start,int intVehicleNo,IList<WCSCELL> allNode)
        {
            var allOtherRmsLocat = await rmsvehiclesRepository.GetCurrentCellRmsVehicleExcptSelf(start.f_z,intVehicleNo);
            FilterOtherRmsLocations(start,allOtherRmsLocat);
            if (allOtherRmsLocat == null || allOtherRmsLocat.Count ==0)
            {
                return new List<WCSCELL>();
            }
            return allNode.Where(a =>allOtherRmsLocat.Contains(a.cell_code)).ToList();
        }


        private void FilterOtherRmsLocations(WCSCELL start,List<string> allOtherRmsLocat)
        {
            if (allOtherRmsLocat == null)
            {
                return;
            }
            allOtherRmsLocat.RemoveAll(c => c == start.cell_code.ToString());
            var cheackCellEnd = commonOption.GetCellFromZXY(start.cell_code);
            var cellgroupEnd = commonOption.GetGroupCellCodeExceptSelf(cheackCellEnd);
            allOtherRmsLocat.RemoveAll(b => cellgroupEnd.Contains(b));
            for (int i = allOtherRmsLocat.Count - 1; i >= 0; i--)
            {
                var cell = commonOption.GetCellFromZXY(allOtherRmsLocat[i]);
                if (cell != null && cell.cell_type ==10)
                {
                    allOtherRmsLocat.RemoveAt(i);
                }
            }





        }


    }
}
