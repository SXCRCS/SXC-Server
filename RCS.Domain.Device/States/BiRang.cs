using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Azure.Core.HttpHeader;
using static Kean.Domain.Device.States.PLogicAlgorithm;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 四向车对应逻辑封装的 具体逻辑的算法
    /// </summary>
    public class BiRang
        (
        ICommandBus commandBus,
        IServiceProvider serviceProvider,
        CommonOption com,
        AStar astart,
        ILogger<BiRang> _logger,
        IRMSTaskRepository irmstaskRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        ICellCommonRepository cellCommonRepository,
        IRmsInstructionsRepository irmInstructionsRepository,
        IDictDataRepRepository dictDataRepRepository,
         PLogicAlgorithm pLogicAlgorithm
        )
    {
        
      //  private readonly ILogger<CommonOption> _logger;
        //共给基础类
      //  public AStarAlgorithmMapp aStarAlgorithmMapp;
      //  public IRMSTaskRepository irmstaskRepository;
      //  public IRmsvehiclesRepository rmsvehiclesRepository;
       // public ICellCommonRepository cellCommonRepository;
      //  public IRmsInstructionsRepository irmInstructionsRepository;
      //  public IDictDataRepRepository dictDataRepRepository;
       // public PLogicAlgorithm pLogicAlgorithm;
        // rmsSelcect 用来保证一个车不会被多个任务同时选择
        public static object rmsSelcectLock = new();

        #region 旧版本避让
        /// <summary>
        /// 空车 避让   主动 和 被动
        /// 1.其他车避让  ook 20260529
        /// </summary>
        /// <param name="task"></param>
        public async Task<bool> IdleRmsEvasionTask(RMSTasks task, string rmsNo,
            string requestInstrStartCell = null,
            string requestInstrEndCell = null,
            string requestLockedCell = null)
        {
            //出库路口出库完成后车需要坐避让动作  
            //1.需要作避让的车 在对应出库完成的终点位置 在Cell 表中配置需要避让位置，避让位置设置在主线
            //2.在这增加个选车逻辑，每次任务完成时候  找下有没有就近入库口的入库任务没选车的直接就近选车   就不用避让了
            //3.没有在生成避让任务  ，任务发送的时候避让任务永远先发 去起点的任务也是先发优先级高的也要先发
            try
            {
                #region  1.常规校验 车表中存在当前车不 自动 连接
                if (string.IsNullOrEmpty(rmsNo) == true)
                {
                    //string Message = "要避让的车辆编码为空，请检查";
                    //_logger.LogInformation(1,"避让车号-空:"+Message);
                    //task.remark = "要避让的车辆编码为空，请检查";
                    //await irmstaskRepository.UpdateAsyncRemark(task);

                    string Message = "要避让的车辆编码为空，请检查";
                    _logger.LogInformation(1, "避让车号-空:" + Message);
                    var updateremark = Message;
                    if (!string.Equals(updateremark, task.remark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateremark}",
                            clue = updateremark,
                            task = task
                        });
                    }


                    return false;
                }

                //避让车的车表信息 
                var rmsCar = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(rmsNo));
                if (rmsCar == null)
                {
                    //string Message = "数据库中未查到避让车辆" + rmsNo + "，请检查";
                    // _logger.LogInformation("当前车号数据库中没有:" + Message);
                    // task.remark = "当前车号数据库中没有";
                    // await irmstaskRepository.UpdateAsyncRemark(task);


                    string Message = "数据库中未查到避让车辆" + rmsNo + "，请检查";
                    _logger.LogInformation(1, "避让车号-空:" + Message);
                    var updateremark = Message;
                    if (!string.Equals(updateremark, task.remark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateremark}",
                            clue = updateremark,
                            task = task
                        });
                    }


                    return false;
                }

                var boolCheack = await com.CheckRmsAutoUseful(rmsNo, serviceProvider);
                if (boolCheack == false)
                {
                    //task.remark = "车辆连接状态异常";
                    //await irmstaskRepository.UpdateAsyncRemark(task);

                    var updateremark = rmsNo.ToString() + "车辆连接状态异常或者货位类型配置错误";
                    if (!string.Equals(updateremark, task.remark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateremark}",
                            clue = updateremark,
                            task = task
                        });
                    }


                    return false;
                }
                #endregion

                #region   2.本车避让 本车避让  任务终点是物流线  本车进行避让   主动避让  用于任务完成
                //if (task.Rms_no.ToString() == rmsNo)
                if (string.Equals(task.Rms_no.ToString(), rmsNo, StringComparison.OrdinalIgnoreCase))
                {
                    #region 旧版本 Update KUn 6.0
                    #region 如果rmstask的终点位置是物流线，则生成避让任务 
                    //获取终点位置货位信息
                    var endcell = com.GetCellFromZXY(task.End_Cell);
                    List<WCSCELL> allUsefulBRcell = new();
                    if (endcell != null)
                    {
                        //必须是站台 对接站台可以
                        if (string.IsNullOrEmpty(endcell.cell_code_wms) == false && endcell.cell_code_wms.Length >= 4)
                        {
                            //特殊位置生成避让任务的终点
                            if (endcell.stack != null && endcell.stack.Length >= 8)
                            {
                                //  string[] birangEnd = endcell.stack.Split(';');
                                string[] birangEnd = endcell.stack.Split(';').Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                                string birangCell = string.Empty;



                                foreach (var br in birangEnd)
                                {
                                    if (string.IsNullOrEmpty(br))
                                    {
                                        continue;
                                    }
                                    //用内存值查询基本属性
                                    var brc = com.GetCellFromZXY(br);



                                    //判断当前避让点的通道有没有任务（起点是这  终点是这的任务）， 当前避让点没车  
                                    var boolTarget = await TargetHaveRmsOrHaveTask(brc);
                                    if (boolTarget == true)
                                    {
                                        //目标点有车或者有任务，则寻找下一个目标点
                                        continue;
                                    }
                                    allUsefulBRcell.Add(brc);

                                    #region  出库任务完成 就近选对应入库口的任务  如果没任务 选就近避让点避让
                                    //先判断下有没有入库任务存在   就近先选车不生成避让任务
                                    //有避让位置
                                    //1.需要生成避让任务
                                    //2.先判断当前避让位置有没有任务  没有判断下就近入库口有没有入库任务 有选当前车  没有生成避让任务
                                    //判断2个点，当前位置有么有车   当前位置有没有正在去的任务的车
                                    //if (endcell.cell_InRelation != null)
                                    //{
                                    //    string[] cell_InRelation = endcell.cell_InRelation.Split(';');
                                    //    foreach (var item in cell_InRelation)
                                    //    {
                                    //        if (string.IsNullOrEmpty(item))
                                    //        {
                                    //            continue;
                                    //        }
                                    //        #region  携带入库站台  
                                    //        //判断有没有当前起点的入库任务并且没有选车的
                                    //        //1.没分车任务
                                    //        var inStartRmsTask = await irmstaskRepository.GetRMSTasksStartCount(item);
                                    //        if (inStartRmsTask.Count() > 0)
                                    //        {
                                    //            //2.当前位置是不是有车
                                    //            var rmsCurrent = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(item);
                                    //            if (rmsCurrent.Count() <= 0)
                                    //            {
                                    //                //3.有无当前起点的没分车的入库任务 item 当前入库口
                                    //                var inStartRmsTaskCur = await irmstaskRepository.GetRMSTasksStart(item);

                                    //                //当前位置没车  就把当前出库完成的车分过去 
                                    //                bool re = await pLogicAlgorithm.TaskAlreadSelectRmsUpdateInfoAsync(inStartRmsTaskCur, rmsCar);
                                    //                if (re == true)
                                    //                {
                                    //                    return true;
                                    //                }
                                    //                else
                                    //                {
                                    //                    //取出数据库配置的避让点 data表
                                    //                    birangCell = await GetBestBiRangLocal(rmsCar);
                                    //                    if (string.IsNullOrEmpty(birangCell))
                                    //                    {
                                    //                        //没找到还得用这个点
                                    //                        var rmsVehicle = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(br);
                                    //                        if (rmsVehicle.Count() > 0)
                                    //                        {
                                    //                            //有四向车在当前避让点
                                    //                            continue;
                                    //                        }

                                    //                        var rmsTask = await irmstaskRepository.GetRMSTasks(br);
                                    //                        if (rmsTask.Count() > 0)
                                    //                        {
                                    //                            continue;
                                    //                        }
                                    //                        birangCell = br;
                                    //                    }
                                    //                    break;
                                    //                }
                                    //            }
                                    //        }
                                    //        else
                                    //        {
                                    //            //取出数据库配置的避让点 data表
                                    //            birangCell = await GetBestBiRangLocal(rmsCar);
                                    //            if (string.IsNullOrEmpty(birangCell))
                                    //            {

                                    //                //birangEnd

                                    //                //没找到还得用这个点
                                    //                var rmsVehicle = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(br);
                                    //                if (rmsVehicle.Count() > 0)
                                    //                {
                                    //                    //有四向车在当前避让点
                                    //                    continue;
                                    //                }

                                    //                var rmsTask = await irmstaskRepository.GetRMSTasks(br);
                                    //                if (rmsTask.Count() > 0)
                                    //                {
                                    //                    continue;
                                    //                }
                                    //                birangCell = br;
                                    //            }
                                    //        }
                                    //        #endregion
                                    //        break;
                                    //    }
                                    //}
                                    #endregion


                                    //if (!string.IsNullOrEmpty(birangCell))
                                    //{

                                    //    break;
                                    //}
                                }


                                if (allUsefulBRcell.Count > 0)
                                {
                                    var brRequestContext = new PLogicAlgorithm.BrPointRequestContext { };

                                    WCSCELL statrNode = com.GetCellFromZXY(rmsCar.current_cell);
                                    var brSelectResult = await pLogicAlgorithm.SelectBestBrCellAsync(
                                    statrNode,
                                    allUsefulBRcell,
                                    rmsCar.rms_id,
                                    rmsCar.current_layer,
                                    preferredMaxSteps: 20
                                    );
                                    if (brSelectResult != null)
                                    {
                                        birangCell = brSelectResult.EndCell.cell_code;
                                    }
                                }


                                if (string.IsNullOrEmpty(birangCell))
                                {

                                    string Message = rmsNo + "没找到避让点。";
                                    _logger.LogInformation("IdleRmsEvasionTask****" + Message);
                                    return false;
                                }
                                #region 插入避让任务  任务类型是100  Kevin

                                //没避让任务才能插入避让任务
                                var ifAviodTask = await RmsHaveBRTask(rmsNo);
                                if (ifAviodTask == false)
                                {
                                    var entity = new RMSTasks
                                    {
                                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                                        Relative_task_no = -1,
                                        //用来看他为了避让从哪到哪的
                                        Start_Device = task.Start_Device,
                                        End_Device = task.End_Device,
                                        Start_cell = birangCell,
                                        Current_Cell = "0",
                                        End_Cell = birangCell,
                                        Rms_Id = rmsCar.rms_id,
                                        Rms_no = task.Rms_no,
                                        pallet_barcode = task.Rms_no.ToString(),
                                        status = 1, //已经选完车了
                                        origin_pallet_barcode = task.pallet_barcode.ToString(),
                                        deal_flag = 0,
                                        task_level = 0,
                                        remark = "避让任务",
                                        task_kind = 100,
                                        br_back = 0,
                                        create_time = DateTime.Now,
                                        Start_Z = task.Start_Z,
                                        End_Z = task.End_Z,
                                        Error_SplitStatus = 0
                                    };

                                    var result = await irmstaskRepository.RMSInsertNewTask(entity);

                                    if (result)
                                    {
                                        string Message = task.Rms_no + "完成当前送货任务，所在位置属于特殊位置，生成避让任务。避让终点为：" + birangCell;
                                        _logger.LogInformation(1, "IdleRmsEvasionTask****本车避让****" + Message);
                                    }
                                }
                                #endregion
                            }
                        }
                    }
                    #endregion
                    #endregion

                    #region 如果rmstask的终点位置是物流线，则生成避让任务 
                    //获取终点位置货位信息
                    //var endcell = com.GetCellFromZXY(task.End_Cell);
                    //if (endcell != null)
                    //{
                    //    //必须是站台 对接站台可以
                    //    if (string.IsNullOrEmpty(endcell.cell_code_wms) == false && endcell.cell_code_wms.Length >= 4)
                    //    {
                    //        //特殊位置生成避让任务的终点
                    //        if (endcell.stack != null && endcell.stack.Length >= 8)
                    //        {
                    //            //StringBuilder outBoundOri = new();
                    //            //var allOutTask =  await  irmstaskRepository.GetAllOutTasKWaitCar(rmsCar.current_layer);
                    //            // foreach (var itemallOutTask in allOutTask)
                    //            // {
                    //            //     if (itemallOutTask.Rms_no ==0 && itemallOutTask.Rms_Id ==0 && itemallOutTask.status ==0)
                    //            //     {
                    //            //         outBoundOri.Append(itemallOutTask.Start_cell).Append(';');
                    //            //     }
                    //            // }
                    //            //outBoundOri.Append(endcell.stack);
                    //            //string outBoundOristr = outBoundOri.ToString();
                    //            //  string[] birangEnd = endcell.stack.Split(';');
                    //            //string[] birangEnd = outBoundOristr.Split(';').Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    //            string[] birangEnd = endcell.stack.Split(';').Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    //            string birangCell = string.Empty;

                    //            #region  出库任务完成 顺路接入入库站台
                    //            //先判断下有没有入库任务存在   就近先选车不生成避让任务
                    //            //有避让位置
                    //            //1.需要生成避让任务
                    //            //2.先判断当前避让位置有没有任务  没有判断下就近入库口有没有入库任务 有选当前车  没有生成避让任务
                    //            //判断2个点，当前位置有么有车   当前位置有没有正在去的任务的车
                    //            if (endcell.cell_InRelation != null)
                    //            {
                    //                string[] cell_InRelation = endcell.cell_InRelation.Split(';');
                    //                foreach (var item in cell_InRelation)
                    //                {
                    //                    if (string.IsNullOrEmpty(item))
                    //                    {
                    //                        continue;
                    //                    }
                    //                    #region  携带入库站台  
                    //                    //判断有没有当前起点的入库任务并且没有选车的
                    //                    //1.没分车任务
                    //                    var inStartRmsTask = await irmstaskRepository.GetRMSTasksStartCount(item);
                    //                    if (inStartRmsTask.Count() > 0)
                    //                    {
                    //                        //2.当前位置是不是有车
                    //                        var rmsCurrent = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(item);
                    //                        if (rmsCurrent.Count() <= 0)
                    //                        {
                    //                            //3.有无当前起点的没分车的入库任务 item 当前入库口
                    //                            var inStartRmsTaskCur = await irmstaskRepository.GetRMSTasksStart(item);

                    //                            //当前位置没车  就把当前出库完成的车分过去 
                    //                            bool re = await pLogicAlgorithm.TaskAlreadSelectRmsUpdateInfoAsync(inStartRmsTaskCur, rmsCar);
                    //                            if (re == true)
                    //                            {
                    //                                return true;
                    //                            }
                    //                        }
                    //                    }
                    //                    break;
                    //                    #endregion
                    //                }
                    //            }
                    //            #endregion

                    //            birangCell = await SelectActiveOutboundEvasionByHeatPoolAsync(rmsCar, endcell, birangEnd);

                    //            if (string.IsNullOrEmpty(birangCell))
                    //            {

                    //                string Message = rmsNo + "没找到避让点。";
                    //                _logger.LogInformation("IdleRmsEvasionTask****" + Message);
                    //                return false;
                    //            }


                    //            #region 插入避让任务  任务类型是
                    //            var ifAviodTask = await RmsHaveBRTask(rmsNo);
                    //            if (ifAviodTask == false)
                    //            {
                    //                var entity = new RMSTasks
                    //                {
                    //                    Task_no = await com.GetRmsTaskNo(serviceProvider),
                    //                    Relative_task_no = -1,
                    //                    //用来看他为了避让从哪到哪的
                    //                    Start_Device = task.Start_Device,
                    //                    End_Device = task.End_Device,
                    //                    Start_cell = birangCell,
                    //                    Current_Cell = "0",
                    //                    End_Cell = birangCell,
                    //                    Rms_Id = rmsCar.rms_id,
                    //                    Rms_no = task.Rms_no,
                    //                    pallet_barcode = task.Rms_no.ToString(),
                    //                    status = 1, //已经选完车了
                    //                    origin_pallet_barcode = task.pallet_barcode.ToString(),
                    //                    deal_flag = 0,
                    //                    task_level = 0,
                    //                    remark = "避让任务",
                    //                    task_kind = 100,
                    //                    br_back = 0,
                    //                    create_time = DateTime.Now,
                    //                    Start_Z = task.Start_Z,
                    //                    End_Z = task.End_Z,
                    //                    Error_SplitStatus = 0
                    //                };

                    //                var result = await irmstaskRepository.RMSInsertNewTask(entity);

                    //                if (result)
                    //                {
                    //                    string Message = task.Rms_no + "完成当前送货任务，所在位置属于特殊位置，生成避让任务。避让终点为：" + birangCell;
                    //                    _logger.LogInformation(1, "IdleRmsEvasionTask****本车避让****" + Message);
                    //                }
                    //            }
                    //            #endregion

                    //        }
                    //    }
                    //}
                    #endregion
                }
                #endregion

                #region  3.其他车避让 被动避让 用的载货避让
                //空车避让     避让时候判断当前车的区域  被动避让
                else
                {
                    var chCell = com.GetDictValue("出库物流线");
                    if (chCell != null && chCell.Contains(rmsCar.current_cell))
                    {
                        return false;

                    }
                    #region 公共变量定义
                    //1.找到避让车当前位置   根据当前车位置找就近的上下母轨  最大行程是7
                    //2.向上或者向下行进 7  找到母轨当作原点就蹦出来 
                    //3.母轨向左 向右 寻找最多5步，  如果避让车是同向 比较X，Y， 水平方向  垂直方向
                    //4.找到母轨  判断母轨向左右数量 为0的 就走到母轨的找到对应垂直方向的下一个原点
                    //5. 特殊子轨 从左侧算第二条  
                    //取出当前车位置对应的货位信息
                    var rmsCurrentCarLocalInfo = com.GetCellFromZXY(rmsCar.current_cell);
                    //取出当前车所在的层  利用层取出当前层的所有货位的时时状态
                    int intLayer = Convert.ToInt32(rmsCurrentCarLocalInfo.f_z);
                    //利用当前层 取出当前货位的所有信息
                    var curAllCell = await cellCommonRepository.GetAllCurCell(intLayer);
                    //车的所有信息  当前层的所有车的信息
                    var curAllLayerCar = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(intLayer);
                    //当前层所有货位中货位编码是当前车所在位置的
                    WCSCELL startNode = curAllCell.Where(a => a.cell_code == rmsCar.current_cell).FirstOrDefault();
                    //定义个终点货位层   最后选出的点位
                    WCSCELL endNode = null;
                    //定义节点
                    List<Node> brRouteNode = new();
                    //上主轨的原点
                    WCSCELL originUp = null;
                    //下主轨的原点
                    WCSCELL originDown = null;
                    //所有可用的原点 找到的主轨点 
                    List<WCSCELL> allUsefulOrigin = new();
                    //所有可以避让的货位
                    List<WCSCELL> allUsefulBRCell = new();
                    //取出不能停车点  地图上定义不能停车点
                    var cannotGo = com.GetDictValue("不能停车");
                    var cannotGoCharge = com.GetDictValue("AllChargingPositions");

                    #endregion

                    #region 根据车的当前位置，找到最近的母轨，作为原点  （出库区域设定个特殊逻辑  后续的就不会有找不到的区域  因为空车不在子轨停） 
                    //首先车应该是在货位和子轨道上  在母轨的就不找了 直接拿当前点当母轨 上下母轨的寻找间距是写死的  需要调整
                    if (startNode.cell_type == 1 || (startNode.cell_type == 10 && startNode.double_fork == 1))
                    {
                        #region  1.向上寻找母轨原点  是按当前车位置向上
                        //四向车在货位 或者 子轨道
                        //向上寻找母轨   大点找  找到就跳出遍历
                        //向上找
                        for (int i = 1; i < 9; i++)
                        {
                            //向上,寻找母轨  货位表中有的 是当前层的  是当前X排的  是当前列的
                            var upNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y - i && a.cell_type > 0).FirstOrDefault();
                            //找出第一个最近下母轨点位
                            if (upNode != null)
                            {
                                // 是母轨
                                if (upNode.cell_type == 10 && upNode.double_fork != 1)
                                {
                                    //当前原点没车的  结合当前原点是母轨
                                    if (curAllLayerCar.Where(a => a.current_cell == upNode.cell_code).Any() == false)
                                    {
                                        //原点位没有车  是母轨
                                        originUp = upNode;
                                        //搞到可用避让原点点位里
                                        allUsefulOrigin.Add(upNode);
                                    }
                                    break;
                                }
                            }
                            else
                            {
                                //立柱或其他，导致这个方向都不可用
                                break;
                            }
                        }
                        #endregion

                        #region 2.向下寻找母轨原点  是按照当前车位置向下 16
                        for (int i = 1; i < 12; i++)
                        {
                            //向下 ,寻找母轨  只找垂直方向的
                            var downNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y + i && a.cell_type > 0).FirstOrDefault();
                            // 向下寻找母轨   并且没车占用的
                            if (downNode != null)
                            {
                                if (downNode.cell_type == 10 && downNode.double_fork != 1)
                                {
                                    if (curAllLayerCar.Where(a => a.current_cell == downNode.cell_code).Any() == false)
                                    {
                                        //点位没有车
                                        originDown = downNode;
                                        allUsefulOrigin.Add(downNode);
                                    }
                                    break;
                                }
                            }
                            else
                            {
                                //立柱或其他，导致这个方向都不可用
                                break;
                            }
                        }
                        #endregion
                    }
                    else
                    {
                        //四向车在母轨道上
                        originUp = startNode;
                        //当前主轨原点直接加
                        allUsefulOrigin.Add(originUp);
                    }
                    #endregion

                    #region 找到母轨原点 从母轨原点 向左右，选取出这些点 来作为避让点的依据（判断不可达：有车，当前货位有车run_status_rms>0 不可,还要考虑单向路 找了8步 最多6台车极限都不肯找不到）
                    //上轨原点开始找   向左向右最多找8步    先找点就行  把车搞走     找到点之后在进行排序 排序 判断当前 点位被没被占用 和锁定
                    //后续重复路径发送部分在计算 发与不发等待  生成避让任务把优先级拉到最高 

                    //上轨道原点
                    if (originUp != null)
                    {
                        var checkOriginCell = originUp;

                        #region    1.向左找点  通过找到的主轨 向左找点  （待补充   出库区域有4个点不能向左找）
                        for (int i = 1; i < 20; i++)
                        {
                            //向左
                            #region 特殊点位不能向左  预留  出库 12115 部分右侧的4个点 把他变成向的  
                            bool addLeft = true;
                            #endregion
                            //选点的时候就判断了当前点位有没有车   并不用在乎当前点位被没被锁定  锁定了就发送任务时候等释放就行  排队算 算算
                            if (addLeft == true)
                            {
                                //从当前时时货位中取出 当前层能对应上的  Y列也是当前列的 主轨 横向找 所以列不变  排X排向左找8个   找的必须是主轨 并且没被车锁定和占用的
                                checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x - i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                                if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                                {
                                    allUsefulOrigin.Add(checkOriginCell);
                                }
                                else
                                {
                                    //没有货位，或者有车，则说明后续的都不可达
                                    break;
                                }
                            }
                        }
                        #endregion

                        #region 2.向右找点 通过找到的主轨原点 向右找点
                        for (int i = 1; i < 8; i++)
                        {
                            //向右
                            checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                            if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                            {
                                allUsefulOrigin.Add(checkOriginCell);
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                        #endregion

                    }

                    //下轨道原点  左右的最大单元格 设置的8个   横向 数数
                    if (originDown != null)
                    {
                        var checkOriginCell = originDown;

                        #region    1.下轨道原点 向左找点
                        for (int i = 1; i < 10; i++)
                        {
                            //向左
                            #region 特殊点位不能向左 （入库一侧 或者 出库一侧 不能向左的点）
                            bool addLeft = true;
                            #endregion

                            //判断出对应排不能向左的   不让找点
                            if (addLeft == true)
                            {
                                //找出时时的当前车  层是当前层的  列是当前列的  排向左是递减 是轨道的 没被占用的
                                checkOriginCell = curAllCell.Where(a => a.f_z == originDown.f_z && a.f_y == originDown.f_y && a.f_x == (originDown.f_x - i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                                if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                                {
                                    allUsefulOrigin.Add(checkOriginCell);
                                }
                                else
                                {
                                    //没有货位，或者有车，则说明后续的都不可达
                                    break;
                                }
                            }
                        }
                        #endregion

                        #region  2.下轨原点 向右找点
                        for (int i = 1; i < 8; i++)
                        {
                            //向右
                            checkOriginCell = curAllCell.Where(a => a.f_z == originDown.f_z && a.f_y == originDown.f_y && a.f_x == (originDown.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                            //取出的点当前层有没有车占用着
                            if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                            {
                                allUsefulOrigin.Add(checkOriginCell);
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                        #endregion 
                    }

                    #endregion

                    #region  出库口  没自动生成避让任务的 
                    if (rmsCurrentCarLocalInfo.cell_code_wms != null && rmsCurrentCarLocalInfo.cell_type == 10 && allUsefulOrigin.Count() == 0)
                    {
                        #region  1.向上寻找母轨原点  是按当前车位置向上
                        //四向车在货位 或者 子轨道
                        //向上寻找母轨   大点找  找到就跳出遍历
                        //向上找
                        for (int i = 1; i < 20; i++)
                        {
                            var upNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y - i && a.cell_type > 0).FirstOrDefault();

                            //找出第一个最近下母轨点位
                            if (upNode != null)
                            {
                                // 是母轨
                                if (upNode.cell_type == 10 && upNode.double_fork != 1)
                                {
                                    //当前原点没车的  结合当前原点是母轨
                                    if (curAllLayerCar.Where(a => a.current_cell == upNode.cell_code).Any() == false)
                                    {
                                        //原点位没有车  是母轨
                                        originUp = upNode;
                                        //搞到可用避让原点点位里
                                        allUsefulOrigin.Add(upNode);
                                    }
                                    continue;
                                }
                            }
                            else
                            {
                                //立柱或其他，导致这个方向都不可用
                                break;
                            }
                        }
                        #endregion

                        #region 2.向右找点 通过找到的主轨原点 向右找点
                        for (int i = 1; i < 20; i++)
                        {
                            if (originUp != null)
                            {
                                //向右
                                var checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                                // 获取第二个元素（如果存在）
                                if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                                {
                                    allUsefulOrigin.Add(checkOriginCell);
                                }
                                else
                                {
                                    //没有货位，或者有车，则说明后续的都不可达
                                    continue;
                                }
                            }

                        }
                        #endregion





                    }
                    #endregion

                    #region 找到所有可避让的货位,排序（可避让的货位条件：同组货位里没有车，该货位没被wcs锁定,不能被任务task后续指令锁定的货位）
                    //目的是找货位   找到货位没被锁定的  不关心主轨道被没被锁定  因为主轨是复用的 发哪段任务锁哪段  边锁边释放 
                    //主轨上找到原点 就能找到原点开始向左右延伸点
                    if (allUsefulOrigin != null)
                    {
                        //去除当前车号对应的任务的每个多锁定的点  当前任务 需要被避让的任务
                        var taskLaterLockedCell = await pLogicAlgorithm.GetOneRmsLaterLockedCell(task.Rms_no.ToString());
                        //前面找主轨的找到可用的原点的儿子     找货位的思路是当前货位  向上或者向下都可以用    需不需要考虑下当前货位有问题被禁用  走不了车了（待补充逻辑  补充了字典表中不能停车点位的判断）
                        //判断cell_status 货位状态不 利用货位状态去禁用当前货位不能走车了   但是需不需要增加细化的当前货位 走空车 还是载货的车
                        //遍历寻找  一个个上位 挨个试试呗
                        foreach (var mugui in allUsefulOrigin)
                        {
                            if (mugui?.f_x == null)
                            {
                                continue;
                            }
                            #region    1.向上找货位 allUsefulBRCell 主轨道可避让点对应的货位  判断货位 可以不可以作为避让货位
                            //要判断  1.找出当前点不是被锁定的点   2.找的同组货位里面有没有车  3.不判断任务  因为任务下发就会锁定  ，这条路会被多次选
                            //向上，找货位  找出同层 同排  母轨上移动一个位置的货位，让车进去
                            var upCell = curAllCell.Where(a => a.f_z == mugui.f_z && a.f_x == mugui.f_x && a.f_y == mugui.f_y - 1 && a.cell_type == 1).FirstOrDefault();
                            if (upCell != null)
                            {
                                //判断当前任务锁定的货位  是不是和避让车选的货位存在交集  存在剔除
                                if (taskLaterLockedCell.Contains(upCell.cell_code) == true)
                                {
                                    continue;
                                }

                                // 取出当前找到的避让货位的所有的同组货位的集合
                                List<WCSCELL> sameGroup = com.GetGroupCell(upCell);
                                //当前找出的同组货位的所有货位的 唯一货位编码
                                var compareCellCode = sameGroup.Select(a => a.cell_code).Distinct();
                                //当前车时时的唯一货位编码
                                var compareRmsCode = curAllLayerCar.Select(a => a.current_cell).Distinct();
                                //两者中是否有相同的坐标
                                var compareSameValue = compareCellCode.Intersect(compareRmsCode);
                                if (compareSameValue.Count() == 0)
                                {
                                    //考虑不让是边界点停车   预留给出库区域 任务完成时候车等待用的   还考虑的是车避让边界点时候车探货的开关是不是会误触发给
                                    // 给电气减负  这个待测试    减少死胡同提高灵活度
                                    //if (upCell.is_edge != 1)
                                    if (!cannotGoCharge.Contains(upCell.cell_code))
                                    {
                                        //判断了不能停车点
                                        if (cannotGo.Contains(upCell.cell_code) == false)
                                        {
                                            allUsefulBRCell.Add(upCell);
                                        }
                                    }
                                }
                            }
                            #endregion

                            #region  2. 向下  利用儿子找孙子的货位
                            //向下，找货位
                            var downCell = curAllCell.Where(a => a.f_z == mugui.f_z && a.f_x == mugui.f_x && a.f_y == mugui.f_y + 1 && a.cell_type == 1 /*&& (a.CellStatus == 0 || a.CellStatus == null)*/).FirstOrDefault();
                            if (downCell != null)
                            {
                                if (taskLaterLockedCell.Contains(downCell.cell_code) == true)
                                {
                                    continue;
                                }
                                //同组货物里没有车
                                //找出当前找打货位的对应的所有同组货位
                                List<WCSCELL> sameGroup = com.GetGroupCell(downCell); ;
                                //找出同组货位的所有点 唯一货位点
                                var compareCellCode = sameGroup.Select(a => a.cell_code).Distinct();
                                //所有车的坐标
                                var compareRmsCode = curAllLayerCar.Select(a => a.current_cell).Distinct();
                                //两者中是否有相同的坐标  
                                var compareSameValue = compareCellCode.Intersect(compareRmsCode);
                                //不合格的就给当前的踢掉
                                if (compareSameValue.Count() == 0)
                                {
                                    //if (downCell.is_edge != 1)
                                    if (!cannotGoCharge.Contains(downCell.cell_code))

                                    {
                                        if (cannotGo.Contains(downCell.cell_code) == false)
                                        {
                                            allUsefulBRCell.Add(downCell);
                                        }
                                    }
                                }
                            }
                            #endregion
                        }
                    }
                    #endregion

                    #region 计算可避让的货位的距离(利用空车避让算法 算出车走的步数)，如果距离小于15步，则选择该货位
                    //避让时候不去当前通道有车的  减少这种情况
                    //foreach (var br in allUsefulBRCell)
                    //{

                    //    //计算路径
                    //    var routeNode =await pLogicAlgorithm.GetBRRouteNodeAsync(startNode, br, rmsCar.rms_id);
                    //    if (routeNode !=null )
                    //    {  //A*空车算法找出 拐点最晒路径   小车最大步数单元是20步
                    //        if (routeNode.Count() < 20)
                    //        {
                    //            endNode = br;
                    //            brRouteNode = routeNode;
                    //            break;
                    //        }

                    //    }

                    //}

                    // ========== KingKUn 1.0 Step5：选点前剔除已占用避让终点（未完成 task100 + 进程预占） ==========
                    if (UsePassiveEvasionReserve)
                    {
                        var occupiedCells = await BuildPassiveBrOccupiedCellsAsync();
                        FilterBrCandidatesByOccupied(allUsefulBRCell, occupiedCells);
                    }

                    //Update  KUn 5.0 传入请求车当前指令段(instr) 用于相向/锁定格 算权重评分
                    var brRequestContext = new PLogicAlgorithm.BrPointRequestContext
                    {
                        ConflictCellCode = rmsCar.current_cell,
                        RequestInstrStartCell = requestInstrStartCell,
                        RequestInstrEndCell = requestInstrEndCell,
                        RequestLockedCell = requestLockedCell

                    };
                    //Update KUn 5.0 发起避让车 和挡路车 位置校验
                    var brSelectResult = await pLogicAlgorithm.SelectBestBrCellAsync(
                        startNode,
                        allUsefulBRCell,
                        rmsCar.rms_id,
                        intLayer,
                        brRequestContext,
                        preferredMaxSteps: 20);

                    if (brSelectResult != null)
                    {
                        endNode = brSelectResult.EndCell;
                        brRouteNode = brSelectResult.Route;
                    }














                    //如果最小单元没找到合适的 就找第一个  第一个是最短的 我瞎说的
                    if (endNode == null && allUsefulBRCell.Any() == true)
                    {
                        //如果有可取的货为，但没有小于很近的，则去第一个
                        endNode = allUsefulBRCell.First();
                    }
                    #endregion

                    #region 找不到避让位置跳轨寻找 Update KUn 4.0 特殊机械设计
                    if (endNode == null)
                    {
                        var taskLaterLockedCell = await pLogicAlgorithm.GetOneRmsLaterLockedCell(task.Rms_no.ToString());
                        var rmsGotoRoad = await GetHaveTaskRmsEvasionRoad333(rmsCar, taskLaterLockedCell.ToString());
                        if (rmsGotoRoad != null && rmsGotoRoad.Count > 0)
                        {

                            //endNode = rmsGotoRoad.First();
                            // ========== KingKUn 1.0 Step5：跳轨候选同样剔除占用 ==========
                            if (UsePassiveEvasionReserve)
                            {
                                var occupiedJump = await BuildPassiveBrOccupiedCellsAsync();
                                FilterBrCandidatesByOccupied(rmsGotoRoad, occupiedJump);
                            }

                            var brRequestContext1 = new PLogicAlgorithm.BrPointRequestContext
                            {
                                ConflictCellCode = rmsCar.current_cell,
                                RequestInstrStartCell = requestInstrStartCell,
                                RequestInstrEndCell = requestInstrEndCell,
                                RequestLockedCell = requestLockedCell

                            };
                            //Update KUn 5.0 发起避让车 和挡路车 位置校验
                            var brSelectResult1 = await pLogicAlgorithm.SelectBestBrCellAsync(
                                startNode,
                                rmsGotoRoad,
                                rmsCar.rms_id,
                                intLayer,
                                brRequestContext1,
                                preferredMaxSteps: 20);

                            if (brSelectResult1 != null)
                            {
                                endNode = brSelectResult1.EndCell;
                            }





                        }

                    }


                    #endregion




                    #region 插入避让任务和拆分的指令  如果上面写特殊位置避让的  写在这2之后
                    if (startNode != null && endNode != null)
                    {
                        //已有避让任务，则不生成新的避让任务(避让返回任务除外)
                        #region 如果车辆已有回库的任务，起点是连续出库的出库口 ，则不生成避让 这个出库口的车如果有回库任务，不在对当前车生成避让任务

                        var _rmsTaskRep = await irmstaskRepository.GetRmsTaskFromNo(Convert.ToInt32(rmsNo));
                        string spencialArea = com.GetDictValue("出库物流线") ?? "None";
                        //当前避让车有起点是集中出库口的任务  这个车不生成避让任务
                        //var alreadHaveHuikuTask = _rmsTaskRep.AsQueryable().Where(a => com.OneLayerHuikuCellCode.ToString().Contains(a.Start_cell)).Count();
                        var alreadHaveHuikuTask = _rmsTaskRep.AsQueryable().Where(a => spencialArea.Contains(a.Start_cell)).Count();


                        if (alreadHaveHuikuTask > 0)
                        {

                            string Message = rmsNo + "已有回库任务的车，在特定区域，不能生成避让任务";
                            _logger.LogInformation("IdleRmsEvasionTask****被动避让" + Message + "临时日志");
                            return false;

                        }
                        #endregion

                        #region 插入RMSTask  避让任务  起点终点都是终点
                        var re = await RmsHaveBRTask(rmsNo);
                        if (re == false)
                        {
                            // ========== KingKUn 1.0 Step5：原直接 INSERT（注释保留） ==========
                            // var entity = new RMSTasks { ... Start_cell = endNode.cell_code, task_kind = 100 ... };
                            // var result = await irmstaskRepository.RMSInsertNewTask(entity);
                            // KingKUn 1.0 Step5：预占成功后再插库
                            var result = await TryInsertPassiveBrTaskWithReserveAsync(
                                task, rmsCar, rmsNo, startNode, endNode, intLayer, "被动避让");
                            if (result)
                            {
                                string Message = rmsNo + "生成避让任务，起点：" + startNode.cell_code + ",终点：" + endNode.cell_code;
                                _logger.LogInformation("IdleRmsEvasionTask****被动避让****" + Message);
                            }
                            return result;
                        }
                        #endregion
                    }
                    else
                    {
                        string Message = "正常任务：" + task.pallet_barcode + "。阻挡的空闲车为：" + rmsNo + "#" + rmsCar.current_cell + "。未找到避让任务的终点或起点，请检查";
                        _logger.LogInformation("IdleRmsEvasionTask*****空车被动避让任务执行的时候没有找到避让点****" + Message);
                    }
                    #endregion
                }
                #endregion

                return false;
            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "IdleRmsEvasionTask****方法异常****" + ex.Message + "****Stacktrack****" + ex.StackTrace);
                //return false;
                throw new Exception("IdleRmsEvasionTask", ex);
            }
        }
        #endregion


        #region  注释
        //public async Task<bool> IdleRmsEvasionTask(RMSTasks task, string rmsNo,
        // string requestInstrStartCell = null,
        // string requestInstrEndCell = null,
        // string requestLockedCell = null)
        //{
        //    //出库路口出库完成后车需要坐避让动作  
        //    //1.需要作避让的车 在对应出库完成的终点位置 在Cell 表中配置需要避让位置，避让位置设置在主线
        //    //2.在这增加个选车逻辑，每次任务完成时候  找下有没有就近入库口的入库任务没选车的直接就近选车   就不用避让了
        //    //3.没有在生成避让任务  ，任务发送的时候避让任务永远先发 去起点的任务也是先发优先级高的也要先发
        //    try
        //    {
        //        #region  1.常规校验 车表中存在当前车不 自动 连接
        //        if (string.IsNullOrEmpty(rmsNo) == true)
        //        {
        //            string Message = "要避让的车辆编码为空，请检查";
        //            _logger.LogInformation(1, "避让车号-空:" + Message);
        //            var updateremark = Message;
        //            if (!string.Equals(updateremark, task.remark))
        //            {
        //                await commandBus.Execute(new UpdateRMSTaskClueCommand
        //                {
        //                    clueLog = $"任务号{task.Task_no}{updateremark}",
        //                    clue = updateremark,
        //                    task = task
        //                });
        //            }


        //            return false;
        //        }

        //        //避让车的车表信息 
        //        var rmsCar = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(rmsNo));
        //        if (rmsCar == null)
        //        {

        //            string Message = "数据库中未查到避让车辆" + rmsNo + "，请检查";
        //            _logger.LogInformation(1, "避让车号-空:" + Message);
        //            var updateremark = Message;
        //            if (!string.Equals(updateremark, task.remark))
        //            {
        //                await commandBus.Execute(new UpdateRMSTaskClueCommand
        //                {
        //                    clueLog = $"任务号{task.Task_no}{updateremark}",
        //                    clue = updateremark,
        //                    task = task
        //                });
        //            }


        //            return false;
        //        }

        //        var boolCheack = await com.CheckRmsAutoUseful(rmsNo, serviceProvider);
        //        if (boolCheack == false)
        //        {
        //            var updateremark = rmsNo.ToString() + "车辆连接状态异常或者货位类型配置错误";
        //            if (!string.Equals(updateremark, task.remark))
        //            {
        //                await commandBus.Execute(new UpdateRMSTaskClueCommand
        //                {
        //                    clueLog = $"任务号{task.Task_no}{updateremark}",
        //                    clue = updateremark,
        //                    task = task
        //                });
        //            }


        //            return false;
        //        }
        //        #endregion

        //        #region   2.本车避让 本车避让  任务终点是物流线  本车进行避让   主动避让  用于任务完成
        //        if (string.Equals(task.Rms_no.ToString(), rmsNo, StringComparison.OrdinalIgnoreCase))
        //        {
        //            var endcell = com.GetCellFromZXY(task.End_Cell);
        //            if (endcell != null
        //                && !string.IsNullOrEmpty(endcell.cell_code_wms)
        //                && endcell.cell_code_wms.Length >= 4
        //                && !string.IsNullOrEmpty(endcell.stack)
        //                && endcell.stack.Length >= 8)
        //            {
        //                var birangEnd = endcell.stack.Split(';', StringSplitOptions.RemoveEmptyEntries);

        //                if (!string.IsNullOrEmpty(endcell.cell_InRelation))
        //                {
        //                    foreach (var item in endcell.cell_InRelation.Split(';', StringSplitOptions.RemoveEmptyEntries))
        //                    {
        //                        if (string.IsNullOrEmpty(item))
        //                            continue;

        //                        var inStartRmsTask = await irmstaskRepository.GetRMSTasksStartCount(item);
        //                        if (!inStartRmsTask.Any())
        //                            break;

        //                        var rmsCurrent = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(item);
        //                        if (!rmsCurrent.Any())
        //                        {
        //                            var inStartRmsTaskCur = await irmstaskRepository.GetRMSTasksStart(item);
        //                            if (await pLogicAlgorithm.TaskAlreadSelectRmsUpdateInfoAsync(inStartRmsTaskCur, rmsCar))
        //                                return true;
        //                        }

        //                        break;
        //                    }
        //                }

        //                return await TryCreateActiveOutboundEvasionAsync(task, rmsCar, rmsNo, endcell, birangEnd);
        //            }

        //            return false;
        //        }
        //        #endregion

        //        #region  3.其他车避让 被动避让 用的载货避让
        //        //空车避让     避让时候判断当前车的区域  被动避让
        //        else
        //        {
        //            if (await ShouldSkipPassiveForActiveOutboundAsync(rmsNo))
        //            {
        //                _logger.LogInformation(
        //                    "IdleRmsEvasionTask****Update KUn 11.0****跳过被动 车={Rms} 主动避让进行中或已有task100",
        //                    rmsNo);
        //                return false;
        //            }
        //           var chCell =   com.GetDictValue("出库物流线");
        //            if (chCell!=null && chCell.Contains(rmsCar.current_cell))
        //            {
        //                return false;

        //            }


        //            #region 公共变量定义
        //            //1.找到避让车当前位置   根据当前车位置找就近的上下母轨  最大行程是7
        //            //2.向上或者向下行进 7  找到母轨当作原点就蹦出来 
        //            //3.母轨向左 向右 寻找最多5步，  如果避让车是同向 比较X，Y， 水平方向  垂直方向
        //            //4.找到母轨  判断母轨向左右数量 为0的 就走到母轨的找到对应垂直方向的下一个原点
        //            //5. 特殊子轨 从左侧算第二条  
        //            //取出当前车位置对应的货位信息
        //            var rmsCurrentCarLocalInfo = com.GetCellFromZXY(rmsCar.current_cell);
        //            //取出当前车所在的层  利用层取出当前层的所有货位的时时状态
        //            int intLayer = Convert.ToInt32(rmsCurrentCarLocalInfo.f_z);
        //            //利用当前层 取出当前货位的所有信息
        //            var curAllCell = await cellCommonRepository.GetAllCurCell(intLayer);
        //            //车的所有信息  当前层的所有车的信息
        //            var curAllLayerCar = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(intLayer);
        //            //当前层所有货位中货位编码是当前车所在位置的
        //            WCSCELL startNode = curAllCell.Where(a => a.cell_code == rmsCar.current_cell).FirstOrDefault();
        //            //定义个终点货位层   最后选出的点位
        //            WCSCELL endNode = null;
        //            //定义节点
        //            List<Node> brRouteNode = new();
        //            //上主轨的原点
        //            WCSCELL originUp = null;
        //            //下主轨的原点
        //            WCSCELL originDown = null;
        //            //所有可用的原点 找到的主轨点 
        //            List<WCSCELL> allUsefulOrigin = new();
        //            //所有可以避让的货位
        //            List<WCSCELL> allUsefulBRCell = new();
        //            //取出不能停车点  地图上定义不能停车点
        //            var cannotGo = com.GetDictValue("不能停车");
        //            var cannotGoCharge = com.GetDictValue("AllChargingPositions");

        //            #endregion

        //            #region 根据车的当前位置，找到最近的母轨，作为原点  （出库区域设定个特殊逻辑  后续的就不会有找不到的区域  因为空车不在子轨停） 
        //            //首先车应该是在货位和子轨道上  在母轨的就不找了 直接拿当前点当母轨 上下母轨的寻找间距是写死的  需要调整
        //            if (startNode.cell_type == 1 || (startNode.cell_type == 10 && startNode.double_fork == 1))
        //            {
        //                #region  1.向上寻找母轨原点  是按当前车位置向上
        //                //四向车在货位 或者 子轨道
        //                //向上寻找母轨   大点找  找到就跳出遍历
        //                //向上找
        //                for (int i = 1; i < 9; i++)
        //                {
        //                    //向上,寻找母轨  货位表中有的 是当前层的  是当前X排的  是当前列的
        //                    var upNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y - i && a.cell_type > 0).FirstOrDefault();
        //                    //找出第一个最近下母轨点位
        //                    if (upNode != null)
        //                    {
        //                        // 是母轨
        //                        if (upNode.cell_type == 10 && upNode.double_fork != 1)
        //                        {
        //                            //当前原点没车的  结合当前原点是母轨
        //                            if (curAllLayerCar.Where(a => a.current_cell == upNode.cell_code).Any() == false)
        //                            {
        //                                //原点位没有车  是母轨
        //                                originUp = upNode;
        //                                //搞到可用避让原点点位里
        //                                allUsefulOrigin.Add(upNode);
        //                            }
        //                            break;
        //                        }
        //                    }
        //                    else
        //                    {
        //                        //立柱或其他，导致这个方向都不可用
        //                        break;
        //                    }
        //                }
        //                #endregion

        //                #region 2.向下寻找母轨原点  是按照当前车位置向下 16
        //                for (int i = 1; i < 12; i++)
        //                {
        //                    //向下 ,寻找母轨  只找垂直方向的
        //                    var downNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y + i && a.cell_type > 0).FirstOrDefault();
        //                    // 向下寻找母轨   并且没车占用的
        //                    if (downNode != null)
        //                    {
        //                        if (downNode.cell_type == 10 && downNode.double_fork != 1)
        //                        {
        //                            if (curAllLayerCar.Where(a => a.current_cell == downNode.cell_code).Any() == false)
        //                            {
        //                                //点位没有车
        //                                originDown = downNode;
        //                                allUsefulOrigin.Add(downNode);
        //                            }
        //                            break;
        //                        }
        //                    }
        //                    else
        //                    {
        //                        //立柱或其他，导致这个方向都不可用
        //                        break;
        //                    }
        //                }
        //                #endregion
        //            }
        //            else
        //            {
        //                //四向车在母轨道上
        //                originUp = startNode;
        //                //当前主轨原点直接加
        //                allUsefulOrigin.Add(originUp);
        //            }
        //            #endregion

        //            #region 找到母轨原点 从母轨原点 向左右，选取出这些点 来作为避让点的依据（判断不可达：有车，当前货位有车run_status_rms>0 不可,还要考虑单向路 找了8步 最多6台车极限都不肯找不到）
        //            //上轨原点开始找   向左向右最多找8步    先找点就行  把车搞走     找到点之后在进行排序 排序 判断当前 点位被没被占用 和锁定
        //            //后续重复路径发送部分在计算 发与不发等待  生成避让任务把优先级拉到最高 

        //            //上轨道原点
        //            if (originUp != null)
        //            {
        //                var checkOriginCell = originUp;

        //                #region    1.向左找点  通过找到的主轨 向左找点  （待补充   出库区域有4个点不能向左找）
        //                for (int i = 1; i < 20; i++)
        //                {
        //                    //向左
        //                    #region 特殊点位不能向左  预留  出库 12115 部分右侧的4个点 把他变成向的  
        //                    bool addLeft = true;
        //                    #endregion
        //                    //选点的时候就判断了当前点位有没有车   并不用在乎当前点位被没被锁定  锁定了就发送任务时候等释放就行  排队算 算算
        //                    if (addLeft == true)
        //                    {
        //                        //从当前时时货位中取出 当前层能对应上的  Y列也是当前列的 主轨 横向找 所以列不变  排X排向左找8个   找的必须是主轨 并且没被车锁定和占用的
        //                        checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x - i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
        //                        if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
        //                        {
        //                            allUsefulOrigin.Add(checkOriginCell);
        //                        }
        //                        else
        //                        {
        //                            //没有货位，或者有车，则说明后续的都不可达
        //                            break;
        //                        }
        //                    }
        //                }
        //                #endregion

        //                #region 2.向右找点 通过找到的主轨原点 向右找点
        //                for (int i = 1; i < 8; i++)
        //                {
        //                    //向右
        //                    checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
        //                    if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
        //                    {
        //                        allUsefulOrigin.Add(checkOriginCell);
        //                    }
        //                    else
        //                    {
        //                        //没有货位，或者有车，则说明后续的都不可达
        //                        break;
        //                    }
        //                }
        //                #endregion

        //            }

        //            //下轨道原点  左右的最大单元格 设置的8个   横向 数数
        //            if (originDown != null)
        //            {
        //                var checkOriginCell = originDown;

        //                #region    1.下轨道原点 向左找点
        //                for (int i = 1; i < 10; i++)
        //                {
        //                    //向左
        //                    #region 特殊点位不能向左 （入库一侧 或者 出库一侧 不能向左的点）
        //                    bool addLeft = true;
        //                    #endregion

        //                    //判断出对应排不能向左的   不让找点
        //                    if (addLeft == true)
        //                    {
        //                        //找出时时的当前车  层是当前层的  列是当前列的  排向左是递减 是轨道的 没被占用的
        //                        checkOriginCell = curAllCell.Where(a => a.f_z == originDown.f_z && a.f_y == originDown.f_y && a.f_x == (originDown.f_x - i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
        //                        if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
        //                        {
        //                            allUsefulOrigin.Add(checkOriginCell);
        //                        }
        //                        else
        //                        {
        //                            //没有货位，或者有车，则说明后续的都不可达
        //                            break;
        //                        }
        //                    }
        //                }
        //                #endregion

        //                #region  2.下轨原点 向右找点
        //                for (int i = 1; i < 8; i++)
        //                {
        //                    //向右
        //                    checkOriginCell = curAllCell.Where(a => a.f_z == originDown.f_z && a.f_y == originDown.f_y && a.f_x == (originDown.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
        //                    //取出的点当前层有没有车占用着
        //                    if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
        //                    {
        //                        allUsefulOrigin.Add(checkOriginCell);
        //                    }
        //                    else
        //                    {
        //                        //没有货位，或者有车，则说明后续的都不可达
        //                        break;
        //                    }
        //                }
        //                #endregion 
        //            }

        //            #endregion

        //            #region  出库口  没自动生成避让任务的 
        //            if (rmsCurrentCarLocalInfo.cell_code_wms != null && rmsCurrentCarLocalInfo.cell_type == 10 && allUsefulOrigin.Count() == 0)
        //            {
        //                #region  1.向上寻找母轨原点  是按当前车位置向上
        //                //四向车在货位 或者 子轨道
        //                //向上寻找母轨   大点找  找到就跳出遍历
        //                //向上找
        //                for (int i = 1; i < 20; i++)
        //                {
        //                    var upNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y - i && a.cell_type > 0).FirstOrDefault();

        //                    //找出第一个最近下母轨点位
        //                    if (upNode != null)
        //                    {
        //                        // 是母轨
        //                        if (upNode.cell_type == 10 && upNode.double_fork != 1)
        //                        {
        //                            //当前原点没车的  结合当前原点是母轨
        //                            if (curAllLayerCar.Where(a => a.current_cell == upNode.cell_code).Any() == false)
        //                            {
        //                                //原点位没有车  是母轨
        //                                originUp = upNode;
        //                                //搞到可用避让原点点位里
        //                                allUsefulOrigin.Add(upNode);
        //                            }
        //                            continue;
        //                        }
        //                    }
        //                    else
        //                    {
        //                        //立柱或其他，导致这个方向都不可用
        //                        break;
        //                    }
        //                }
        //                #endregion

        //                #region 2.向右找点 通过找到的主轨原点 向右找点
        //                for (int i = 1; i < 20; i++)
        //                {
        //                    if (originUp != null)
        //                    {
        //                        //向右
        //                        var checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
        //                        // 获取第二个元素（如果存在）
        //                        if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
        //                        {
        //                            allUsefulOrigin.Add(checkOriginCell);
        //                        }
        //                        else
        //                        {
        //                            //没有货位，或者有车，则说明后续的都不可达
        //                            continue;
        //                        }
        //                    }

        //                }
        //                #endregion





        //            }
        //            #endregion

        //            #region 找到所有可避让的货位,排序（可避让的货位条件：同组货位里没有车，该货位没被wcs锁定,不能被任务task后续指令锁定的货位）
        //            //目的是找货位   找到货位没被锁定的  不关心主轨道被没被锁定  因为主轨是复用的 发哪段任务锁哪段  边锁边释放 
        //            //主轨上找到原点 就能找到原点开始向左右延伸点
        //            if (allUsefulOrigin != null)
        //            {
        //                //去除当前车号对应的任务的每个多锁定的点  当前任务 需要被避让的任务
        //                var taskLaterLockedCell = await pLogicAlgorithm.GetOneRmsLaterLockedCell(task.Rms_no.ToString());
        //                //前面找主轨的找到可用的原点的儿子     找货位的思路是当前货位  向上或者向下都可以用    需不需要考虑下当前货位有问题被禁用  走不了车了（待补充逻辑  补充了字典表中不能停车点位的判断）
        //                //判断cell_status 货位状态不 利用货位状态去禁用当前货位不能走车了   但是需不需要增加细化的当前货位 走空车 还是载货的车
        //                //遍历寻找  一个个上位 挨个试试呗
        //                foreach (var mugui in allUsefulOrigin)
        //                {
        //                    if (mugui?.f_x == null)
        //                    {
        //                        continue;
        //                    }
        //                    #region    1.向上找货位 allUsefulBRCell 主轨道可避让点对应的货位  判断货位 可以不可以作为避让货位
        //                    //要判断  1.找出当前点不是被锁定的点   2.找的同组货位里面有没有车  3.不判断任务  因为任务下发就会锁定  ，这条路会被多次选
        //                    //向上，找货位  找出同层 同排  母轨上移动一个位置的货位，让车进去
        //                    var upCell = curAllCell.Where(a => a.f_z == mugui.f_z && a.f_x == mugui.f_x && a.f_y == mugui.f_y - 1 && a.cell_type == 1).FirstOrDefault();
        //                    if (upCell != null)
        //                    {
        //                        //判断当前任务锁定的货位  是不是和避让车选的货位存在交集  存在剔除
        //                        if (taskLaterLockedCell.Contains(upCell.cell_code) == true)
        //                        {
        //                            continue;
        //                        }

        //                        // 取出当前找到的避让货位的所有的同组货位的集合
        //                        List<WCSCELL> sameGroup = com.GetGroupCell(upCell);
        //                        //当前找出的同组货位的所有货位的 唯一货位编码
        //                        var compareCellCode = sameGroup.Select(a => a.cell_code).Distinct();
        //                        //当前车时时的唯一货位编码
        //                        var compareRmsCode = curAllLayerCar.Select(a => a.current_cell).Distinct();
        //                        //两者中是否有相同的坐标
        //                        var compareSameValue = compareCellCode.Intersect(compareRmsCode);
        //                        if (compareSameValue.Count() == 0)
        //                        {
        //                            //考虑不让是边界点停车   预留给出库区域 任务完成时候车等待用的   还考虑的是车避让边界点时候车探货的开关是不是会误触发给
        //                            // 给电气减负  这个待测试    减少死胡同提高灵活度
        //                            //if (upCell.is_edge != 1)
        //                            if (!cannotGoCharge.Contains(upCell.cell_code))
        //                            {
        //                                //判断了不能停车点
        //                                if (cannotGo.Contains(upCell.cell_code) == false)
        //                                {
        //                                    allUsefulBRCell.Add(upCell);
        //                                }
        //                            }
        //                        }
        //                    }
        //                    #endregion

        //                    #region  2. 向下  利用儿子找孙子的货位
        //                    //向下，找货位
        //                    var downCell = curAllCell.Where(a => a.f_z == mugui.f_z && a.f_x == mugui.f_x && a.f_y == mugui.f_y + 1 && a.cell_type == 1 /*&& (a.CellStatus == 0 || a.CellStatus == null)*/).FirstOrDefault();
        //                    if (downCell != null)
        //                    {
        //                        if (taskLaterLockedCell.Contains(downCell.cell_code) == true)
        //                        {
        //                            continue;
        //                        }
        //                        //同组货物里没有车
        //                        //找出当前找打货位的对应的所有同组货位
        //                        List<WCSCELL> sameGroup = com.GetGroupCell(downCell); ;
        //                        //找出同组货位的所有点 唯一货位点
        //                        var compareCellCode = sameGroup.Select(a => a.cell_code).Distinct();
        //                        //所有车的坐标
        //                        var compareRmsCode = curAllLayerCar.Select(a => a.current_cell).Distinct();
        //                        //两者中是否有相同的坐标  
        //                        var compareSameValue = compareCellCode.Intersect(compareRmsCode);
        //                        //不合格的就给当前的踢掉
        //                        if (compareSameValue.Count() == 0)
        //                        {
        //                            //if (downCell.is_edge != 1)
        //                            if (!cannotGoCharge.Contains(downCell.cell_code))

        //                            {
        //                                if (cannotGo.Contains(downCell.cell_code) == false)
        //                                {
        //                                    allUsefulBRCell.Add(downCell);
        //                                }
        //                            }
        //                        }
        //                    }
        //                    #endregion
        //                }
        //            }
        //            #endregion

        //            #region 计算可避让的货位的距离(利用空车避让算法 算出车走的步数)，如果距离小于15步，则选择该货位
        //            //避让时候不去当前通道有车的  减少这种情况
        //            //foreach (var br in allUsefulBRCell)
        //            //{

        //            //    //计算路径
        //            //    var routeNode =await pLogicAlgorithm.GetBRRouteNodeAsync(startNode, br, rmsCar.rms_id);
        //            //    if (routeNode !=null )
        //            //    {  //A*空车算法找出 拐点最晒路径   小车最大步数单元是20步
        //            //        if (routeNode.Count() < 20)
        //            //        {
        //            //            endNode = br;
        //            //            brRouteNode = routeNode;
        //            //            break;
        //            //        }

        //            //    }

        //            //}

        //            //Update  KUn 5.0 传入请求车当前指令段(instr) 用于相向/锁定格 算权重评分
        //            var brRequestContext = new PLogicAlgorithm.BrPointRequestContext
        //            {
        //                ConflictCellCode = rmsCar.current_cell,
        //                RequestInstrStartCell = requestInstrStartCell,
        //                RequestInstrEndCell = requestInstrEndCell,
        //                RequestLockedCell = requestLockedCell

        //            };
        //            //Update KUn 5.0 发起避让车 和挡路车 位置校验
        //            var brSelectResult = await pLogicAlgorithm.SelectBestBrCellAsync(
        //                startNode,
        //                allUsefulBRCell,
        //                rmsCar.rms_id,
        //                intLayer,
        //                brRequestContext,
        //                preferredMaxSteps: 20);

        //            if (brSelectResult != null)
        //            {
        //                endNode = brSelectResult.EndCell;
        //                brRouteNode = brSelectResult.Route;
        //            }














        //            //如果最小单元没找到合适的 就找第一个  第一个是最短的 我瞎说的
        //            if (endNode == null && allUsefulBRCell.Any() == true)
        //            {
        //                //如果有可取的货为，但没有小于很近的，则去第一个
        //                endNode = allUsefulBRCell.First();
        //            }
        //            #endregion

        //            #region 找不到避让位置跳轨寻找 Update KUn 4.0 特殊机械设计
        //            if (endNode == null)
        //            {
        //                var taskLaterLockedCell = await pLogicAlgorithm.GetOneRmsLaterLockedCell(task.Rms_no.ToString());
        //                var rmsGotoRoad = await GetHaveTaskRmsEvasionRoad333(rmsCar, taskLaterLockedCell.ToString());
        //                if (rmsGotoRoad != null && rmsGotoRoad.Count > 0)
        //                {

        //                    //endNode = rmsGotoRoad.First();

        //                    var brRequestContext1 = new PLogicAlgorithm.BrPointRequestContext
        //                    {
        //                        ConflictCellCode = rmsCar.current_cell,
        //                        RequestInstrStartCell = requestInstrStartCell,
        //                        RequestInstrEndCell = requestInstrEndCell,
        //                        RequestLockedCell = requestLockedCell

        //                    };
        //                    //Update KUn 5.0 发起避让车 和挡路车 位置校验
        //                    var brSelectResult1 = await pLogicAlgorithm.SelectBestBrCellAsync(
        //                        startNode,
        //                        rmsGotoRoad,
        //                        rmsCar.rms_id,
        //                        intLayer,
        //                        brRequestContext1,
        //                        preferredMaxSteps: 20);

        //                    if (brSelectResult1 != null)
        //                    {
        //                        endNode = brSelectResult1.EndCell;
        //                    }





        //                }

        //            }


        //            #endregion




        //            #region 插入避让任务和拆分的指令  如果上面写特殊位置避让的  写在这2之后
        //            if (startNode != null && endNode != null)
        //            {
        //                //已有避让任务，则不生成新的避让任务(避让返回任务除外)
        //                #region 如果车辆已有回库的任务，起点是连续出库的出库口 ，则不生成避让 这个出库口的车如果有回库任务，不在对当前车生成避让任务

        //                var _rmsTaskRep = await irmstaskRepository.GetRmsTaskFromNo(Convert.ToInt32(rmsNo));
        //                string spencialArea = com.GetDictValue("出库物流线") ?? "None";
        //                //当前避让车有起点是集中出库口的任务  这个车不生成避让任务
        //                //var alreadHaveHuikuTask = _rmsTaskRep.AsQueryable().Where(a => com.OneLayerHuikuCellCode.ToString().Contains(a.Start_cell)).Count();
        //                var alreadHaveHuikuTask = _rmsTaskRep.AsQueryable().Where(a => spencialArea.Contains(a.Start_cell)).Count();


        //                if (alreadHaveHuikuTask > 0)
        //                {

        //                    string Message = rmsNo + "已有回库任务的车，在特定区域，不能生成避让任务";
        //                    _logger.LogInformation("IdleRmsEvasionTask****被动避让" + Message + "临时日志");
        //                    return false;

        //                }
        //                #endregion

        //                #region 插入RMSTask  避让任务  起点终点都是终点
        //                var re = await RmsHaveBRTask(rmsNo);
        //                if (re == false)
        //                {
        //                    //避让任务 空车避让起点和终点相同  因为避让任务  就是去起点  起点和终点一样
        //                    var entity = new RMSTasks
        //                    {
        //                        Task_no = await com.GetRmsTaskNo(serviceProvider),
        //                        Relative_task_no = -1,
        //                        Start_Device = task.Start_Device,
        //                        End_Device = task.End_Device,
        //                        Start_cell = endNode.cell_code,   //空车避让的起点和终点相同，否则会乱顶货物
        //                        End_Cell = endNode.cell_code,
        //                        Current_Cell = "-",
        //                        Rms_Id = rmsCar.rms_id,
        //                        Rms_no = Convert.ToInt32(rmsCar.rms_name),
        //                        pallet_barcode = rmsCar.rms_name,
        //                        status = 1, //已经选完车了
        //                        origin_pallet_barcode = task.pallet_barcode,
        //                        deal_flag = 0,
        //                        task_level = 0,
        //                        remark = "被动避让",
        //                        br_back = 0,
        //                        create_time = DateTime.Now,
        //                        task_kind = 100,
        //                        Start_Z = task.Start_Z,
        //                        End_Z = task.End_Z,
        //                        Error_SplitStatus = 0
        //                    };
        //                    var result = await irmstaskRepository.RMSInsertNewTask(entity);

        //                    if (result)
        //                    {
        //                        //entity.status = 1;  //不能改为3，会带着货乱跑
        //                        //await irmstaskRepository.updateRmsStatus(entity);
        //                        string Message = rmsNo + "生成避让任务，起点：" + startNode.cell_code + ",终点：" + endNode.cell_code;
        //                        _logger.LogInformation("IdleRmsEvasionTask****被动避让****" + Message);
        //                    }
        //                    return result;
        //                }
        //                #endregion
        //            }
        //            else
        //            {
        //                string Message = "正常任务：" + task.pallet_barcode + "。阻挡的空闲车为：" + rmsNo + "#" + rmsCar.current_cell + "。未找到避让任务的终点或起点，请检查";
        //                _logger.LogInformation("IdleRmsEvasionTask*****空车被动避让任务执行的时候没有找到避让点****" + Message);
        //            }
        //            #endregion
        //        }
        //        #endregion

        //        return false;
        //    }
        //    catch (Exception ex)
        //    {
        //        _logger.LogInformation(1, "IdleRmsEvasionTask****方法异常****" + ex.Message + "****Stacktrack****" + ex.StackTrace);
        //        return false;
        //    }
        //}
        #endregion

        // Update KUn 9.5 同一出库口/stack池串行；进程内预占货位；主动进行中标记
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _outletEvasionLocks = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _outletReservedCells = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, string> _rmsPendingEvasionCell = new(StringComparer.OrdinalIgnoreCase);
        // Update KUn 9.5 主动避让从进入到插入task100全程标记，防止被动避让插队
        private static readonly ConcurrentDictionary<string, byte> _rmsActiveEvasionInProgress = new(StringComparer.OrdinalIgnoreCase);

        #region KingKUn 1.0 Step5 被动避让预占（先占格再 INSERT task100，避免多车抢同一避让点）
        // ---------------------------------------------------------------------------
        // 【旧思路】IdleRmsEvasionTask 选点后直接 RMSInsertNewTask(task_kind=100)
        //           锁格往往等到该避让指令真正 Send 才发生 → 窗口期内多车易选同一 End_Cell
        // 【新思路】占用视图(未完成 task100终点 + 进程预占) → 层锁 → TryReserve → INSERT
        //           失败释放预占；成功预占保留 TTL，覆盖 DB 可见延迟
        // 开关：UsePassiveEvasionReserve（Handler.UseEvasionReserve 每拍同步）
        // 文档：docs/KingKUn1.0-RmsInstructionsSchedule-Implementation.md §4 / §6 Step5
        // ---------------------------------------------------------------------------
        // KingKUn 1.0 Step5：与调度 Handler.UseEvasionReserve 同步；也可单独关闭
        public static bool UsePassiveEvasionReserve = true;
        // 同层串行：选点后的「预占+插库」临界区
        private static readonly ConcurrentDictionary<int, SemaphoreSlim> _passiveBrLayerLocks = new();
        // cell_code -> (rmsKey, 预占时间Utc)
        private static readonly ConcurrentDictionary<string, (string RmsKey, DateTime Utc)> _passiveBrCellOwner =
            new(StringComparer.OrdinalIgnoreCase);
        // rmsKey -> 主避让终点
        private static readonly ConcurrentDictionary<string, string> _passiveBrRmsCell =
            new(StringComparer.OrdinalIgnoreCase);
        // 预占保留时长（插库成功后仍保留一段时间，覆盖 DB 可见延迟）
        private static readonly TimeSpan PassiveBrReserveTtl = TimeSpan.FromSeconds(120);

        /// <summary>
        /// KingKUn 1.0 Step5：占用视图 = 进程内未过期预占 + 未完成 task_kind=100 的 End_Cell(+组货位)。
        /// </summary>
        private async Task<HashSet<string>> BuildPassiveBrOccupiedCellsAsync()
        {
            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var now = DateTime.UtcNow;

            foreach (var kv in _passiveBrCellOwner.ToArray())
            {
                if (now - kv.Value.Utc > PassiveBrReserveTtl)
                {
                    _passiveBrCellOwner.TryRemove(kv.Key, out _);
                    continue;
                }
                occupied.Add(kv.Key);
            }

            try
            {
                var allTasks = await irmstaskRepository.GetTaskList() ?? new List<RMSTasks>();
                foreach (var t in allTasks)
                {
                    if (t == null || t.task_kind != 100 || string.IsNullOrWhiteSpace(t.End_Cell))
                    {
                        continue;
                    }

                    occupied.Add(t.End_Cell);
                    var cell = com.GetCellFromZXY(t.End_Cell);
                    if (cell == null)
                    {
                        continue;
                    }

                    foreach (var g in com.GetGroupCell(cell))
                    {
                        if (!string.IsNullOrEmpty(g?.cell_code))
                        {
                            occupied.Add(g.cell_code);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][Step5] BuildPassiveBrOccupiedCells 异常 {0}", ex.Message);
            }

            return occupied;
        }

        /// <summary>
        /// KingKUn 1.0 Step5：从候选避让点中剔除已占用格。
        /// </summary>
        private static void FilterBrCandidatesByOccupied(List<WCSCELL> candidates, HashSet<string> occupied)
        {
            if (!UsePassiveEvasionReserve || candidates == null || candidates.Count == 0 || occupied == null || occupied.Count == 0)
            {
                return;
            }

            candidates.RemoveAll(c => c != null && !string.IsNullOrEmpty(c.cell_code) && occupied.Contains(c.cell_code));
        }

        /// <summary>
        /// KingKUn 1.0 Step5：释放某车全部被动避让预占。
        /// </summary>
        private static void ReleasePassiveBrReservation(string rmsNo)
        {
            var rmsKey = NormalizeRmsKey(rmsNo);
            if (string.IsNullOrEmpty(rmsKey))
            {
                return;
            }

            _passiveBrRmsCell.TryRemove(rmsKey, out _);
            foreach (var kv in _passiveBrCellOwner.ToArray())
            {
                if (string.Equals(kv.Value.RmsKey, rmsKey, StringComparison.OrdinalIgnoreCase))
                {
                    _passiveBrCellOwner.TryRemove(kv.Key, out _);
                }
            }
        }

        /// <summary>
        /// KingKUn 1.0 Step5：原子预占避让终点及同组货位（按 cell_code 升序，降低交叉死锁）。
        /// </summary>
        private bool TryReservePassiveBrCell(string rmsNo, string cellCode, out string failReason)
        {
            failReason = null;
            if (!UsePassiveEvasionReserve)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(cellCode))
            {
                failReason = "cell empty";
                return false;
            }

            var rmsKey = NormalizeRmsKey(rmsNo);
            var cells = new SortedSet<string>(StringComparer.OrdinalIgnoreCase) { cellCode };
            var cell = com.GetCellFromZXY(cellCode);
            if (cell != null)
            {
                foreach (var g in com.GetGroupCell(cell))
                {
                    if (!string.IsNullOrEmpty(g?.cell_code))
                    {
                        cells.Add(g.cell_code);
                    }
                }
            }

            var now = DateTime.UtcNow;
            // 先检查
            foreach (var c in cells)
            {
                if (_passiveBrCellOwner.TryGetValue(c, out var owner)
                    && (now - owner.Utc) <= PassiveBrReserveTtl
                    && !string.Equals(owner.RmsKey, rmsKey, StringComparison.OrdinalIgnoreCase))
                {
                    failReason = $"cell {c} reserved by {owner.RmsKey}";
                    return false;
                }
            }

            // 再写入；失败则整单回滚
            var added = new List<string>();
            foreach (var c in cells)
            {
                if (_passiveBrCellOwner.TryGetValue(c, out var existing)
                    && (now - existing.Utc) <= PassiveBrReserveTtl
                    && !string.Equals(existing.RmsKey, rmsKey, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var a in added)
                    {
                        _passiveBrCellOwner.TryRemove(a, out _);
                    }
                    failReason = $"cell {c} race with {existing.RmsKey}";
                    return false;
                }

                _passiveBrCellOwner[c] = (rmsKey, now);
                added.Add(c);
            }

            _passiveBrRmsCell[rmsKey] = cellCode;
            return true;
        }

        /// <summary>
        /// KingKUn 1.0 Step5：被动避让插库统一入口 — 层锁 → 占用复核 → 预占 → INSERT；失败释放预占。
        /// UsePassiveEvasionReserve=false 时退回「直接插库」旧行为。
        /// </summary>
        private async Task<bool> TryInsertPassiveBrTaskWithReserveAsync(
            RMSTasks task,
            Rms_vehicles rmsCar,
            string rmsNo,
            WCSCELL startNode,
            WCSCELL endNode,
            int layer,
            string remark)
        {
            if (task == null || rmsCar == null || endNode == null || string.IsNullOrWhiteSpace(endNode.cell_code))
            {
                return false;
            }

            // ========== KingKUn 1.0 Step5：旧路径 — 直接 INSERT（开关关闭） ==========
            if (!UsePassiveEvasionReserve)
            {
                var entityOld = new RMSTasks
                {
                    Task_no = await com.GetRmsTaskNo(serviceProvider),
                    Relative_task_no = -1,
                    Start_Device = task.Start_Device,
                    End_Device = task.End_Device,
                    Start_cell = endNode.cell_code,
                    End_Cell = endNode.cell_code,
                    Current_Cell = "-",
                    Rms_Id = rmsCar.rms_id,
                    Rms_no = Convert.ToInt32(rmsCar.rms_name),
                    pallet_barcode = rmsCar.rms_name,
                    status = 1,
                    origin_pallet_barcode = task.pallet_barcode,
                    deal_flag = 0,
                    task_level = 0,
                    remark = remark,
                    br_back = 0,
                    create_time = DateTime.Now,
                    task_kind = 100,
                    Start_Z = task.Start_Z,
                    End_Z = task.End_Z,
                    Error_SplitStatus = 0
                };
                return await irmstaskRepository.RMSInsertNewTask(entityOld);
            }

            var layerLock = _passiveBrLayerLocks.GetOrAdd(layer, _ => new SemaphoreSlim(1, 1));
            await layerLock.WaitAsync();
            try
            {
                if (await RmsHaveBRTask(rmsNo))
                {
                    return false;
                }

                var occupied = await BuildPassiveBrOccupiedCellsAsync();
                if (occupied.Contains(endNode.cell_code))
                {
                    _logger.LogInformation(1,
                        "[RMS-SCH][KingKUn1.0][Step5] skip insert occupied end={0} rms={1}",
                        endNode.cell_code, rmsNo);
                    return false;
                }

                if (!TryReservePassiveBrCell(rmsNo, endNode.cell_code, out var failReason))
                {
                    _logger.LogInformation(1,
                        "[RMS-SCH][KingKUn1.0][Step5] reserve fail rms={0} end={1} reason={2}",
                        rmsNo, endNode.cell_code, failReason);
                    return false;
                }

                try
                {
                    var entity = new RMSTasks
                    {
                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                        Relative_task_no = -1,
                        Start_Device = task.Start_Device,
                        End_Device = task.End_Device,
                        Start_cell = endNode.cell_code,
                        End_Cell = endNode.cell_code,
                        Current_Cell = "-",
                        Rms_Id = rmsCar.rms_id,
                        Rms_no = Convert.ToInt32(rmsCar.rms_name),
                        pallet_barcode = rmsCar.rms_name,
                        status = 1,
                        origin_pallet_barcode = task.pallet_barcode,
                        deal_flag = 0,
                        task_level = 0,
                        remark = remark + "(KingKUn1.0 Step5预占)",
                        br_back = 0,
                        create_time = DateTime.Now,
                        task_kind = 100,
                        Start_Z = task.Start_Z,
                        End_Z = task.End_Z,
                        Error_SplitStatus = 0
                    };

                    var result = await irmstaskRepository.RMSInsertNewTask(entity);
                    if (result)
                    {
                        // 预占保留 TTL，不立即释放，防止插库后短窗双抢
                        _logger.LogInformation(1,
                            "[RMS-SCH][KingKUn1.0][Step5] insert ok rms={0} start={1} end={2}",
                            rmsNo, startNode?.cell_code, endNode.cell_code);
                    }
                    else
                    {
                        ReleasePassiveBrReservation(rmsNo);
                        _logger.LogInformation(1,
                            "[RMS-SCH][KingKUn1.0][Step5] insert fail release rms={0} end={1}",
                            rmsNo, endNode.cell_code);
                    }

                    return result;
                }
                catch
                {
                    ReleasePassiveBrReservation(rmsNo);
                    throw;
                }
            }
            finally
            {
                layerLock.Release();
            }
        }
        #endregion

        private static string NormalizeRmsKey(string rmsNo) =>
            string.IsNullOrWhiteSpace(rmsNo) ? string.Empty : rmsNo.Trim();

        // Update KUn 11.1 多口共用 stack 时锁+预占同键，否则仍用 outlet 格号
        private static string GetOutletKey(WCSCELL endCell)
        {
            if (endCell == null)
                return string.Empty;
            if (!string.IsNullOrWhiteSpace(endCell.stack) && endCell.stack.Length >= 8)
                return "stack:" + endCell.stack.Trim();
            return endCell.cell_code ?? string.Empty;
        }

        /// <summary>Update KUn 9.5 进程内是否已有该车的避让货位预占。</summary>
        private static bool HasPendingActiveOutboundEvasion(string rmsNo)
        {
            var key = NormalizeRmsKey(rmsNo);
            return !string.IsNullOrEmpty(key) && _rmsPendingEvasionCell.ContainsKey(key);
        }

        /// <summary>Update KUn 9.5 主动避让是否正在进行（选点/插库窗口）。</summary>
        private static bool IsActiveEvasionInProgress(string rmsNo)
        {
            var key = NormalizeRmsKey(rmsNo);
            return !string.IsNullOrEmpty(key) && _rmsActiveEvasionInProgress.ContainsKey(key);
        }

        /// <summary>Update KUn 9.5 标记主动避让开始，供被动入口拦截。</summary>
        private static void MarkActiveEvasionInProgress(string rmsKey)
        {
            if (!string.IsNullOrEmpty(rmsKey))
                _rmsActiveEvasionInProgress[rmsKey] = 0;
        }

        /// <summary>Update KUn 9.5 清除主动避让进行中标记。</summary>
        private static void ClearActiveEvasionInProgress(string rmsKey)
        {
            if (!string.IsNullOrEmpty(rmsKey))
                _rmsActiveEvasionInProgress.TryRemove(rmsKey, out _);
        }

        /// <summary>Update KUn 9.5 / KingKUn 1.0 Step5：主动避让进行中/已预占/被动预占中/已有 task100 时，禁止对该车生成被动避让。</summary>
        public async Task<bool> ShouldSkipPassiveForActiveOutboundAsync(string rmsNo)
        {
            if (IsActiveEvasionInProgress(rmsNo))
                return true;
            if (HasPendingActiveOutboundEvasion(rmsNo))
                return true;
            // KingKUn 1.0 Step5：被动避让预占未过期，也不要再叠一层
            var rmsKey = NormalizeRmsKey(rmsNo);
            if (UsePassiveEvasionReserve
                && !string.IsNullOrEmpty(rmsKey)
                && _passiveBrRmsCell.ContainsKey(rmsKey))
                return true;
            return await RmsHaveBRTask(rmsNo);
        }

        /// <summary>Update KUn 9.5 将同池进程内预占货位并入选点 blocked 集合。</summary>
        private void MergeOutletReservationsIntoBlocked(string outletKey, HashSet<string> blocked)
        {
            if (string.IsNullOrEmpty(outletKey))
                return;
            if (!_outletReservedCells.TryGetValue(outletKey, out var reserved))
                return;
            foreach (var code in reserved.Keys)
                blocked.Add(code);
        }

        /// <summary>Update KUn 9.5 选点成功后预占货位（含组货位），供同池后续车避让。</summary>
        private void ReserveActiveOutboundCell(string outletKey, string rmsKey, string cellCode)
        {
            _rmsPendingEvasionCell[rmsKey] = cellCode;
            var outletSet = _outletReservedCells.GetOrAdd(outletKey,
                _ => new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase));
            outletSet.TryAdd(cellCode, 0);
            var cell = com.GetCellFromZXY(cellCode);
            if (cell == null)
                return;
            foreach (var g in com.GetGroupCell(cell))
            {
                if (!string.IsNullOrEmpty(g?.cell_code))
                    outletSet.TryAdd(g.cell_code, 0);
            }
        }

        /// <summary>Update KUn 9.5 插入 task100 成功或失败时释放预占。</summary>
        private void ReleaseActiveOutboundReservation(string outletKey, string rmsKey, string cellCode)
        {
            _rmsPendingEvasionCell.TryRemove(rmsKey, out _);
            if (string.IsNullOrEmpty(outletKey) || !_outletReservedCells.TryGetValue(outletKey, out var outletSet))
                return;
            outletSet.TryRemove(cellCode, out _);
            var cell = com.GetCellFromZXY(cellCode);
            if (cell == null)
                return;
            foreach (var g in com.GetGroupCell(cell))
            {
                if (!string.IsNullOrEmpty(g?.cell_code))
                    outletSet.TryRemove(g.cell_code, out _);
            }
        }


        /// <summary>
        /// Update KUn 9.5 出库完成主动避让入口：进行中标记 + 同口锁 + 选点预占 + 插入 task100。
        /// </summary>
        private async Task<bool> TryCreateActiveOutboundEvasionAsync(
            RMSTasks task,
            Rms_vehicles rmsCar,
            string rmsNo,
            WCSCELL endcell,
            string[] birangEnd)
        {
            var rmsKey = NormalizeRmsKey(rmsNo);
            if (await ShouldSkipPassiveForActiveOutboundAsync(rmsNo))
                return true;

            var outletKey = GetOutletKey(endcell);
            if (string.IsNullOrEmpty(outletKey))
                return false;

            MarkActiveEvasionInProgress(rmsKey);
            try
            {
                var outletLock = _outletEvasionLocks.GetOrAdd(outletKey, _ => new SemaphoreSlim(1, 1));
                await outletLock.WaitAsync();
                try
                {
                    string birangCell;
                    if (_rmsPendingEvasionCell.TryGetValue(rmsKey, out var pending))
                    {
                        birangCell = pending;
                    }
                    else
                    {
                        birangCell = await SelectActiveOutboundEvasionByHeatPoolAsync(rmsCar, endcell, birangEnd);
                        if (string.IsNullOrEmpty(birangCell))
                        {
                            _logger.LogInformation("IdleRmsEvasionTask****{Rms}没找到避让点。", rmsNo);
                            return false;
                        }

                        ReserveActiveOutboundCell(outletKey, rmsKey, birangCell);
                    }

                    if (await RmsHaveBRTask(rmsNo))
                    {
                        ReleaseActiveOutboundReservation(outletKey, rmsKey, birangCell);
                        return true;
                    }

                    var entity = new RMSTasks
                    {
                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                        Relative_task_no = -1,
                        Start_Device = task.Start_Device,
                        End_Device = task.End_Device,
                        Start_cell = birangCell,
                        Current_Cell = "0",
                        End_Cell = birangCell,
                        Rms_Id = rmsCar.rms_id,
                        Rms_no = task.Rms_no,
                        pallet_barcode = rmsKey,
                        status = 1,
                        origin_pallet_barcode = task.pallet_barcode.ToString(),
                        deal_flag = 0,
                        task_level = 0,
                        remark = "Update KUn 9.5 主动快速避让",
                        task_kind = 100,
                        br_back = 0,
                        create_time = DateTime.Now,
                        Start_Z = task.Start_Z,
                        End_Z = task.End_Z,
                        Error_SplitStatus = 0
                    };

                    var insertOk = await irmstaskRepository.RMSInsertNewTask(entity);
                    if (insertOk)
                    {
                        ReleaseActiveOutboundReservation(outletKey, rmsKey, birangCell);
                        _logger.LogInformation(1,
                            "IdleRmsEvasionTask****本车避让****{Rms} 完成送货后生成避让，终点={Cell}",
                            task.Rms_no, birangCell);
                        return true;
                    }

                    ReleaseActiveOutboundReservation(outletKey, rmsKey, birangCell);
                    return false;
                }
                finally
                {
                    outletLock.Release();
                }
            }
            finally
            {
                ClearActiveEvasionInProgress(rmsKey);
            }
        }














        private readonly SemaphoreSlim _semaphore11 = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 强制跨轨道找点 Update KUn 4.0 机械设计的特殊点位
        /// </summary>
        /// <param name="rms"></param>
        /// <param name="otherLockedCell"></param>
        /// <returns></returns>
        public async Task<List<WCSCELL>> GetHaveTaskRmsEvasionRoad333(Rms_vehicles rms, string otherLockedCell)
        {
            // 等待获取信号量（锁）
            await _semaphore11.WaitAsync();
            try
            {
                List<WCSCELL> canGotoRoad = new();
                List<WCSCELL> canGotoRoadT = new();
                var curAllCell = await cellCommonRepository.GetCell();
                var allRms = await rmsvehiclesRepository.GetRMSVehicleList();

                #region 找到原点可到达的所有母轨点位，可以作为避让的依据（不可达：有车，run_status_rms>0）                
                {
                    WCSCELL origin = curAllCell.Where(a => a.cell_code == rms.current_cell).FirstOrDefault();
                    var checkOriginCell = origin;

                    for (int i = 1; i < 10; i++)
                    {
                        if (i ==6)
                        {

                        }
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
                                for (int k = 0; k < 15; k++)
                                {

                                    var checkSecondCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == (origin.f_x + k) && a.f_y == (origin.f_y + i + 1) && a.run_status_rms == 0).FirstOrDefault();
                                    var checkThirdCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == (origin.f_x - k) && a.f_y == (origin.f_y + i + 2) && a.run_status_rms == 0).FirstOrDefault();

                                    if (checkSecondCell != null
                                        && allRms.Where(a => a.current_cell == checkSecondCell.cell_code).Any() == false
                                        && otherLockedCell.Contains(checkSecondCell.cell_code) == false
                                        && checkThirdCell != null
                                        && allRms.Where(a => a.current_cell == checkThirdCell.cell_code).Any() == false
                                        && otherLockedCell.Contains(checkThirdCell.cell_code) == false)
                                    {

                                        if (string.IsNullOrEmpty(checkSecondCell.cell_code_wms))
                                        {
                                            canGotoRoad.Add(checkSecondCell);
                                            //Update KUn 5.0 
                                            //break;
                                        }
                                        if (string.IsNullOrEmpty(checkThirdCell.cell_code_wms))
                                        {
                                            canGotoRoad.Add(checkThirdCell);
                                            //Update KUn 5.0 
                                            //break;
                                        }
                                    }

                                }
                                if (canGotoRoad.Count ==0)
                                {
                                    for (int p = 0; p < 15; p++)
                                    {

                                        var checkSecondCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == (origin.f_x - p) && a.f_y == (origin.f_y + i + 1) && a.run_status_rms == 0).FirstOrDefault();
                                        var checkThirdCell = curAllCell.Where(a => a.f_z == origin.f_z && a.f_x == (origin.f_x +p) && a.f_y == (origin.f_y + i + 2) && a.run_status_rms == 0).FirstOrDefault();

                                        if (checkSecondCell != null
                                            && allRms.Where(a => a.current_cell == checkSecondCell.cell_code).Any() == false
                                            && otherLockedCell.Contains(checkSecondCell.cell_code) == false
                                            && checkThirdCell != null
                                            && allRms.Where(a => a.current_cell == checkThirdCell.cell_code).Any() == false
                                            && otherLockedCell.Contains(checkThirdCell.cell_code) == false)
                                        {

                                            if (string.IsNullOrEmpty(checkSecondCell.cell_code_wms))
                                            {
                                                canGotoRoad.Add(checkSecondCell);
                                                //Update  KUn 5.0
                                                //break;
                                            }
                                            if (string.IsNullOrEmpty(checkThirdCell.cell_code_wms))
                                            {
                                                canGotoRoad.Add(checkThirdCell);
                                                //Update KUn 5.0 
                                                //break;
                                            }
                                        }

                                    }
                                }
                            }

                        }
                        else
                        {
                            i++;
                        }
                    }





                }
                canGotoRoad.RemoveAll(a => a.cell_type == -1); 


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
                _semaphore11.Release();

            }

        }





        /// <summary>
        /// 死锁强行生成避让任务
        ///  进入环算法
        ///  Update KUn 5.0 避让点位升级
        /// </summary>
        /// <param name="task"></param>
        /// <param name="rmsNo"></param>
        /// <returns></returns>
        public async Task<bool> BidirectionalDeath(RMSTasks task, string rmsNo,
             string requestInstrStartCell = null,
             string requestInstrEndCell = null,
             string requestLockedCell = null)
        {
            //出库路口出库完成后车需要坐避让动作  
            //1.需要作避让的车 在对应出库完成的终点位置 在Cell 表中配置需要避让位置，避让位置设置在主线
            //2.在这增加个选车逻辑，每次任务完成时候  找下有没有就近入库口的入库任务没选车的直接就近选车   就不用避让了
            //3.没有在生成避让任务  ，任务发送的时候避让任务永远先发 去起点的任务也是先发优先级高的也要先发
            try
            {
                #region  1.常规校验 车表中存在当前车不 自动 连接
                if (string.IsNullOrEmpty(rmsNo) == true)
                {
                    //string Message = "要避让的车辆编码为空，请检查";
                    //_logger.LogInformation(1, "避让车号-空:" + Message);
                    //task.remark = "要避让的车辆编码为空，请检查";
                    //await irmstaskRepository.UpdateAsyncRemark(task);

                    string Message = "要避让的车辆编码为空，请检查";
                    _logger.LogInformation(1, "避让车号-空:" + Message);
                    var updateremark = Message;
                    if (!string.Equals(updateremark, task.remark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateremark}",
                            clue = updateremark,
                            task = task
                        });
                    }


                    return false;
                }

                //避让车的车表信息 
                var rmsCar = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(rmsNo));
                if (rmsCar == null)
                {
                    //string Message = "数据库中未查到避让车辆" + rmsNo + "，请检查";
                    //_logger.LogInformation("当前车号数据库中没有:" + Message);
                    //task.remark = "当前车号数据库中没有";
                    //await irmstaskRepository.UpdateAsyncRemark(task);


                    string Message = "数据库中未查到避让车辆" + rmsNo + "，请检查";
                    _logger.LogInformation(1, "避让车号-空:" + Message);
                    var updateremark = Message;
                    if (!string.Equals(updateremark, task.remark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateremark}",
                            clue = updateremark,
                            task = task
                        });
                    }



                    return false;
                }

                var boolCheack = await com.CheckRmsAutoUseful(rmsNo, serviceProvider);
                if (boolCheack == false)
                {
                    var updateremark = rmsNo.ToString()+"车辆连接状态异常或者当前货位类型配置错误"; ;
                    if (!string.Equals(updateremark, task.remark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateremark}",
                            clue = updateremark,
                            task = task
                        });
                    }

                    //task.remark = "车辆连接状态异常";
                    //await irmstaskRepository.UpdateAsyncRemark(task);
                    return false;
                }
                #endregion

                #region  2.其他车避让 被动避让 用的载货避让
                //空车避让     避让时候判断当前车的区域  被动避让
                    #region 公共变量定义
                    //1.找到避让车当前位置   根据当前车位置找就近的上下母轨  最大行程是7
                    //2.向上或者向下行进 7  找到母轨当作原点就蹦出来 
                    //3.母轨向左 向右 寻找最多5步，  如果避让车是同向 比较X，Y， 水平方向  垂直方向
                    //4.找到母轨  判断母轨向左右数量 为0的 就走到母轨的找到对应垂直方向的下一个原点
                    //5. 特殊子轨 从左侧算第二条  
                    //取出当前车位置对应的货位信息
                    var rmsCurrentCarLocalInfo = com.GetCellFromZXY(rmsCar.current_cell);
                    //取出当前车所在的层  利用层取出当前层的所有货位的时时状态
                    int intLayer = Convert.ToInt32(rmsCurrentCarLocalInfo.f_z);
                    //利用当前层 取出当前货位的所有信息
                    var curAllCell = await cellCommonRepository.GetAllCurCell(intLayer);
                    //车的所有信息  当前层的所有车的信息
                    var curAllLayerCar = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(intLayer);
                    //当前层所有货位中货位编码是当前车所在位置的
                    WCSCELL startNode = curAllCell.Where(a => a.cell_code == rmsCar.current_cell).FirstOrDefault();
                    //定义个终点货位层   最后选出的点位
                    WCSCELL endNode = null;
                    //定义节点
                    List<Node> brRouteNode = new();
                    //上主轨的原点
                    WCSCELL originUp = null;
                    //下主轨的原点
                    WCSCELL originDown = null;
                    //所有可用的原点 找到的主轨点 
                    List<WCSCELL> allUsefulOrigin = new();
                    //所有可以避让的货位
                    List<WCSCELL> allUsefulBRCell = new();
                    //取出不能停车点  地图上定义不能停车点
                    var cannotGo = com.GetDictValue("不能停车");
                #endregion

                #region 根据车的当前位置，找到最近的母轨，作为原点  （出库区域设定个特殊逻辑  后续的就不会有找不到的区域  因为空车不在子轨停） 
                //首先车应该是在货位和子轨道上  在母轨的就不找了 直接拿当前点当母轨 上下母轨的寻找间距是写死的  需要调整
                if (startNode.cell_type == 1 || (startNode.cell_type == 10 && startNode.double_fork == 1))
                {
                    #region  1.向上寻找母轨原点  是按当前车位置向上
                    //四向车在货位 或者 子轨道
                    //向上寻找母轨   大点找  找到就跳出遍历
                    //向上找
                    for (int i = 1; i <7; i++)
                    {
                        //向上,寻找母轨  货位表中有的 是当前层的  是当前X排的  是当前列的
                        var upNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y - i && a.cell_type > 0).FirstOrDefault();
                        //找出第一个最近下母轨点位
                        if (upNode != null)
                        {
                            // 是母轨
                            if (upNode.cell_type == 10 && upNode.double_fork != 1)
                            {
                                //当前原点没车的  结合当前原点是母轨
                                //if (curAllLayerCar.Where(a => a.current_cell == upNode.cell_code).Any() == false)

                                //原点位没有车  是母轨
                                originUp = upNode;
                                //搞到可用避让原点点位里
                                allUsefulOrigin.Add(upNode);

                                break;
                            }
                        }
                        else
                        {
                            //立柱或其他，导致这个方向都不可用
                            break;
                        }
                    }
                    #endregion

                    #region 2.向下寻找母轨原点  是按照当前车位置向下
                    for (int i = 1; i < 7; i++)
                    {
                        //向下 ,寻找母轨  只找垂直方向的
                        var downNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y + i && a.cell_type > 0).FirstOrDefault();
                        // 向下寻找母轨   并且没车占用的
                        if (downNode != null)
                        {
                            if (downNode.cell_type == 10 && downNode.double_fork != 1)
                            {
                                //if (curAllLayerCar.Where(a => a.current_cell == downNode.cell_code).Any() == false)

                                //点位没有车
                                originUp = downNode;
                                allUsefulOrigin.Add(downNode);

                                break;
                            }
                        }
                        else
                        {
                            //立柱或其他，导致这个方向都不可用
                            break;
                        }
                    }
                    #endregion
                }
                else
                {
                    //四向车在母轨道上
                    originUp = startNode;
                    //当前主轨原点直接加
                    allUsefulOrigin.Add(originUp);
                }
                    #endregion

                    #region 找到母轨原点 从母轨原点 向左右，选取出这些点 来作为避让点的依据（判断不可达：有车，当前货位有车run_status_rms>0 不可,还要考虑单向路 找了8步 最多6台车极限都不肯找不到）
                    //上轨原点开始找   向左向右最多找8步    先找点就行  把车搞走     找到点之后在进行排序 排序 判断当前 点位被没被占用 和锁定
                    //后续重复路径发送部分在计算 发与不发等待  生成避让任务把优先级拉到最高 

                    //上轨道原点
                    if (originUp != null)
                    {
                        var checkOriginCell = originUp;

                        #region    1.向左找点  通过找到的主轨 向左找点  （待补充   出库区域有4个点不能向左找）
                        for (int i = 1; i < 8; i++)
                        {
                            //向左
                            #region 特殊点位不能向左  预留  出库 12115 部分右侧的4个点 把他变成向的  
                            bool addLeft = true;
                            #endregion
                            //选点的时候就判断了当前点位有没有车   并不用在乎当前点位被没被锁定  锁定了就发送任务时候等释放就行  排队算 算算
                            if (addLeft == true)
                            {
                                //从当前时时货位中取出 当前层能对应上的  Y列也是当前列的 主轨 横向找 所以列不变  排X排向左找8个   找的必须是主轨 并且没被车锁定和占用的
                                checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x - i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                                if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                                {
                                    allUsefulOrigin.Add(checkOriginCell);
                                }
                                else
                                {
                                    //没有货位，或者有车，则说明后续的都不可达
                                    break;
                                }
                            }
                        }
                        #endregion

                        #region 2.向右找点 通过找到的主轨原点 向右找点
                        for (int i = 1; i < 8; i++)
                        {
                            //向右
                            checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                            if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                            {
                                allUsefulOrigin.Add(checkOriginCell);
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                        #endregion

                    }

                    //下轨道原点  左右的最大单元格 设置的8个   横向 数数
                    if (originDown != null)
                    {
                        var checkOriginCell = originDown;

                        #region    1.下轨道原点 向左找点
                        for (int i = 1; i < 8; i++)
                        {
                            //向左
                            #region 特殊点位不能向左 （入库一侧 或者 出库一侧 不能向左的点）
                            bool addLeft = true;
                            #endregion

                            //判断出对应排不能向左的   不让找点
                            if (addLeft == true)
                            {
                                //找出时时的当前车  层是当前层的  列是当前列的  排向左是递减 是轨道的 没被占用的
                                checkOriginCell = curAllCell.Where(a => a.f_z == originDown.f_z && a.f_y == originDown.f_y && a.f_x == (originDown.f_x - i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                                if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                                {
                                    allUsefulOrigin.Add(checkOriginCell);
                                }
                                else
                                {
                                    //没有货位，或者有车，则说明后续的都不可达
                                    break;
                                }
                            }
                        }
                        #endregion

                        #region  2.下轨原点 向右找点
                        for (int i = 1; i < 8; i++)
                        {
                            //向右
                            checkOriginCell = curAllCell.Where(a => a.f_z == originDown.f_z && a.f_y == originDown.f_y && a.f_x == (originDown.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                            //取出的点当前层有没有车占用着
                            if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                            {
                                allUsefulOrigin.Add(checkOriginCell);
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                break;
                            }
                        }
                        #endregion 
                    }

                    #endregion

                    #region  出库口  没自动生成避让任务的 
                    if (rmsCurrentCarLocalInfo.cell_code_wms != null && rmsCurrentCarLocalInfo.cell_type == 10 && allUsefulOrigin.Count() == 0)
                    {
                        #region  1.向上寻找母轨原点  是按当前车位置向上
                        //四向车在货位 或者 子轨道
                        //向上寻找母轨   大点找  找到就跳出遍历
                        //向上找
                        for (int i = 1; i < 20; i++)
                        {
                            var upNode = curAllCell.Where(a => a.f_z == startNode.f_z && a.f_x == startNode.f_x && a.f_y == startNode.f_y - i && a.cell_type > 0).FirstOrDefault();

                            //找出第一个最近下母轨点位
                            if (upNode != null)
                            {
                                // 是母轨
                                if (upNode.cell_type == 10 && upNode.double_fork != 1)
                                {
                                    //当前原点没车的  结合当前原点是母轨
                                    if (curAllLayerCar.Where(a => a.current_cell == upNode.cell_code).Any() == false)
                                    {
                                        //原点位没有车  是母轨
                                        originUp = upNode;
                                        //搞到可用避让原点点位里
                                        allUsefulOrigin.Add(upNode);
                                    }
                                    continue;
                                }
                            }
                            else
                            {
                                //立柱或其他，导致这个方向都不可用
                                break;
                            }
                        }
                    #endregion

                    if (originUp !=null)
                    {
                        #region 2.向右找点 通过找到的主轨原点 向右找点
                        for (int i = 1; i < 20; i++)
                        {
                            //向右
                            var checkOriginCell = curAllCell.Where(a => a.f_z == originUp.f_z && a.f_y == originUp.f_y && a.f_x == (originUp.f_x + i) && a.cell_type == 10 && a.run_status_rms == 0).FirstOrDefault();
                            // 获取第二个元素（如果存在）
                            if (checkOriginCell != null && curAllLayerCar.Where(a => a.current_cell == checkOriginCell.cell_code).Any() == false)
                            {
                                allUsefulOrigin.Add(checkOriginCell);
                            }
                            else
                            {
                                //没有货位，或者有车，则说明后续的都不可达
                                continue;
                            }
                        }
                        #endregion
                    }


                }
                    #endregion

                    #region 找到所有可避让的货位,排序（可避让的货位条件：同组货位里没有车，该货位没被wcs锁定,不能被任务task后续指令锁定的货位）
                    //目的是找货位   找到货位没被锁定的  不关心主轨道被没被锁定  因为主轨是复用的 发哪段任务锁哪段  边锁边释放 
                    //主轨上找到原点 就能找到原点开始向左右延伸点
                    if (allUsefulOrigin != null)
                    {
                        //去除当前车号对应的任务的每个多锁定的点  当前任务 需要被避让的任务
                        var taskLaterLockedCell = await pLogicAlgorithm.GetOneRmsLaterLockedCell(task.Rms_no.ToString());
                        //前面找主轨的找到可用的原点的儿子     找货位的思路是当前货位  向上或者向下都可以用    需不需要考虑下当前货位有问题被禁用  走不了车了（待补充逻辑  补充了字典表中不能停车点位的判断）
                        //判断cell_status 货位状态不 利用货位状态去禁用当前货位不能走车了   但是需不需要增加细化的当前货位 走空车 还是载货的车
                        //遍历寻找  一个个上位 挨个试试呗
                        foreach (var mugui in allUsefulOrigin)
                        {
                            #region    1.向上找货位 allUsefulBRCell 主轨道可避让点对应的货位  判断货位 可以不可以作为避让货位
                            //要判断  1.找出当前点不是被锁定的点   2.找的同组货位里面有没有车  3.不判断任务  因为任务下发就会锁定  ，这条路会被多次选
                            //向上，找货位  找出同层 同排  母轨上移动一个位置的货位，让车进去
                            var upCell = curAllCell.Where(a => a.f_z == mugui.f_z && a.f_x == mugui.f_x && a.f_y == mugui.f_y - 1 && a.cell_type == 1).FirstOrDefault();
                            if (upCell != null)
                            {
                                //判断当前任务锁定的货位  是不是和避让车选的货位存在交集  存在剔除
                                if (taskLaterLockedCell.Contains(upCell.cell_code) == true)
                                {
                                    continue;
                                }

                                // 取出当前找到的避让货位的所有的同组货位的集合
                                List<WCSCELL> sameGroup = com.GetGroupCell(upCell);
                                //当前找出的同组货位的所有货位的 唯一货位编码
                                var compareCellCode = sameGroup.Select(a => a.cell_code).Distinct();
                                //当前车时时的唯一货位编码
                                var compareRmsCode = curAllLayerCar.Select(a => a.current_cell).Distinct();
                                //两者中是否有相同的坐标
                                var compareSameValue = compareCellCode.Intersect(compareRmsCode);
                                if (compareSameValue.Count() == 0)
                                {
                                    //考虑不让是边界点停车   预留给出库区域 任务完成时候车等待用的   还考虑的是车避让边界点时候车探货的开关是不是会误触发给
                                    // 给电气减负  这个待测试    减少死胡同提高灵活度
                                    //if (upCell.is_edge != 1)
                                    {
                                        //判断了不能停车点
                                        if (cannotGo.Contains(upCell.cell_code) == false)
                                        {
                                            allUsefulBRCell.Add(upCell);
                                        }
                                    }
                                }
                            }
                            #endregion

                            #region  2. 向下  利用儿子找孙子的货位
                            //向下，找货位
                            var downCell = curAllCell.Where(a => a.f_z == mugui.f_z && a.f_x == mugui.f_x && a.f_y == mugui.f_y + 1 && a.cell_type == 1 /*&& (a.CellStatus == 0 || a.CellStatus == null)*/).FirstOrDefault();
                            if (downCell != null)
                            {
                                if (taskLaterLockedCell.Contains(downCell.cell_code) == true)
                                {
                                    continue;
                                }
                                //同组货物里没有车
                                //找出当前找打货位的对应的所有同组货位
                                List<WCSCELL> sameGroup = com.GetGroupCell(downCell); ;
                                //找出同组货位的所有点 唯一货位点
                                var compareCellCode = sameGroup.Select(a => a.cell_code).Distinct();
                                //所有车的坐标
                                var compareRmsCode = curAllLayerCar.Select(a => a.current_cell).Distinct();
                                //两者中是否有相同的坐标  
                                var compareSameValue = compareCellCode.Intersect(compareRmsCode);
                                //不合格的就给当前的踢掉
                                if (compareSameValue.Count() == 0)
                                {
                                    if (downCell.is_edge != 1)
                                    {
                                        if (cannotGo.Contains(downCell.cell_code) == false)
                                        {
                                            allUsefulBRCell.Add(downCell);
                                        }
                                    }
                                }
                            }
                            #endregion
                        }
                    }
                    #endregion

                    #region 计算可避让的货位的距离(利用空车避让算法 算出车走的步数)，如果距离小于15步，则选择该货位  旧版本
                    ////避让时候不去当前通道有车的  减少这种情况
                    //foreach (var br in allUsefulBRCell)
                    //{

                    //    //计算路径
                    //    var routeNode = await pLogicAlgorithm.GetBRRouteNodeAsync(startNode, br, rmsCar.rms_id);
                    //    if (routeNode != null)
                    //    {  //A*空车算法找出 拐点最晒路径   小车最大步数单元是20步
                    //        if (routeNode.Count() < 20)
                    //        {
                    //            endNode = br;
                    //            brRouteNode = routeNode;
                    //            break;
                    //        }

                    //    }

                    //}
                    ////如果最小单元没找到合适的 就找第一个  第一个是最短的 我瞎说的
                    //if (endNode == null && allUsefulBRCell.Any() == true)
                    //{
                    //    //如果有可取的货为，但没有小于很近的，则去第一个
                    //    endNode = allUsefulBRCell.First();
                    //}
                #endregion


                #region Update KUn 5.0 计算可避让货位距离 并且择优 
                //避让时候不去当前通道有车的  减少这种情况
                //计算可避让的货位的距离(利用空车避让算法 算出车走的步数)，如果距离小于15步，则选择该货位
                //foreach (var br in allUsefulBRCell)
                //{

                //    //计算路径
                //    var routeNode = await pLogicAlgorithm.GetBRRouteNodeAsync(startNode, br, rmsCar.rms_id);
                //    if (routeNode != null)
                //    {  //A*空车算法找出 拐点最晒路径   小车最大步数单元是20步
                //        if (routeNode.Count() < 20)
                //        {
                //            endNode = br;
                //            brRouteNode = routeNode;
                //            break;
                //        }

                //    }

                //}
                ////如果最小单元没找到合适的 就找第一个  第一个是最短的 我瞎说的
                //if (endNode == null && allUsefulBRCell.Any() == true)
                //{
                //    //如果有可取的货为，但没有小于很近的，则去第一个
                //    endNode = allUsefulBRCell.First();
                //}

                //Update KUn 5.0 原调用仅传挡路车位置

                // ========== KingKUn 1.0 Step5：BidirectionalDeath 选点前剔除占用 ==========
                if (UsePassiveEvasionReserve)
                {
                    var occupiedDeath = await BuildPassiveBrOccupiedCellsAsync();
                    FilterBrCandidatesByOccupied(allUsefulBRCell, occupiedDeath);
                }

                var brRequestContext = new PLogicAlgorithm.BrPointRequestContext
                {
                    ConflictCellCode = rmsCar.current_cell,
                    RequestInstrStartCell = requestInstrStartCell,
                    RequestInstrEndCell = requestInstrEndCell,
                    RequestLockedCell = requestLockedCell

                };

                //Update KUn 5.0  原调用仅传挡路车位置
                var brSelectResult = await pLogicAlgorithm.SelectBestBrCellAsync(
                    startNode,
                    allUsefulBRCell,
                    rmsCar.rms_id,
                    intLayer,
                    brRequestContext,
                    preferredMaxSteps: 20);

                if (brSelectResult != null)
                {
                    endNode = brSelectResult.EndCell;
                    brRouteNode = brSelectResult.Route;
                }




                #endregion






                #region 插入避让任务和拆分的指令  如果上面写特殊位置避让的  写在这2之后
                if (startNode != null && endNode != null)
                    {
                        //已有避让任务，则不生成新的避让任务(避让返回任务除外)
                        #region 如果车辆已有回库的任务，起点是连续出库的出库口 ，则不生成避让 这个出库口的车如果有回库任务，不在对当前车生成避让任务

                        var _rmsTaskRep = await irmstaskRepository.GetRmsTaskFromNo(Convert.ToInt32(rmsNo));
                    string spencialArea = com.GetDictValue("出库物流线") ?? "None";
                    //当前避让车有起点是集中出库口的任务  这个车不生成避让任务
                    //var alreadHaveHuikuTask = _rmsTaskRep.AsQueryable().Where(a => com.OneLayerHuikuCellCode.ToString().Contains(a.Start_cell)).Count();
                    var alreadHaveHuikuTask = _rmsTaskRep.AsQueryable().Where(a => spencialArea.Contains(a.Start_cell)).Count();


                        if (alreadHaveHuikuTask > 0)
                        {

                            string Message = rmsNo + "已有回库任务的车，在特定区域，不能生成避让任务";
                            _logger.LogInformation("IdleRmsEvasionTask****被动避让" + Message + "临时日志");
                            return false;

                        }
                        #endregion

                        #region 插入RMSTask  避让任务  起点终点都是终点
                        var re = await RmsHaveBRTask(rmsNo);
                        if (re == false)
                        {
                            // ========== KingKUn 1.0 Step5：BidirectionalDeath — 原直接 INSERT 注释保留 ==========
                            // var entity = new RMSTasks { ... remark = "被动避让", task_kind = 100 ... };
                            // var result = await irmstaskRepository.RMSInsertNewTask(entity);
                            var result = await TryInsertPassiveBrTaskWithReserveAsync(
                                task, rmsCar, rmsNo, startNode, endNode, intLayer, "被动避让-强行");
                            if (result)
                            {
                                string Message = rmsNo + "生成避让任务，起点：" + startNode.cell_code + ",终点：" + endNode.cell_code;
                                _logger.LogInformation("IdleRmsEvasionTask****被动避让****" + Message);
                            }
                            return result;
                        }
                        #endregion
                    }
                    else
                    {
                        string Message = "正常任务：" + task.pallet_barcode + "。阻挡的空闲车为：" + rmsNo + "#" + rmsCar.current_cell + "。未找到避让任务的终点或起点，请检查";
                        _logger.LogInformation("IdleRmsEvasionTask*****空车被动避让任务执行的时候没有找到避让点****" + Message);
                    }
                    #endregion
                
                #endregion

                return false;
            }
            catch (Exception ex)
            {
                _logger.LogInformation("IdleRmsEvasionTask****方法异常****" + ex.Message + "****Stacktrack****" + ex.StackTrace);
                return false;
            }
        }

        /// <summary>
        /// 四向车有避让任务  避让任务是条码和车号相等 kevin
        /// </summary>
        public async Task <bool> RmsHaveBRTask(string rmsNo)
        {
            var alreadyHaveBRTaskCount = await irmstaskRepository.GetRMSTaskAlreadyHaveAviod(rmsNo);
            if (alreadyHaveBRTaskCount.Count() == 0)
            {
                return false;

            }
            else
            {
                return true;
            }
        }






        /// <summary>
        /// 
        /// 只给出库到出库口 找不到携带的用
        /// 
        /// 给一个四向车找到一个最佳的避让点，有任务，
        /// 无任务，有避让任务，无避让任务，
        /// 是避让任务，出库口，入库口，空托盘出库口，
        /// 回库口，二楼出库口，角落
        /// </summary>
        public async Task<string> GetBestBiRangLocal(Rms_vehicles rms)
        {
            string bestBr = string.Empty;
            try
            {
                //如果四向车在特殊点，去数据库查该点的避让点，如果没有，使用默认的避让逻辑
                var brCellsConfig = GetCellBRName(rms.current_cell);
                List<WCSCELL> allUsefulBRcell = new();
                if (string.IsNullOrEmpty(brCellsConfig) == false)
                {
                    //在Cell 表中配置了个虚拟点   用 虚拟点+ 的避让点 字段  在code里面搜索出点位
                    var brCells = com.GetDictValue(brCellsConfig);
                    //取出用; 隔开的所有的货位
                    //if (brCells != null)
                    //{
                    //    string[] birangCells = brCells.Split(';');
                    //    foreach (var br in birangCells)
                    //    {
                    //        if (string.IsNullOrEmpty(br))
                    //        {
                    //            continue;
                    //        }
                    //        //用内存值查询基本属性
                    //        var brc = com.GetCellFromZXY(br);
                    //        //判断当前避让点的通道有没有任务（起点是这  终点是这的任务）， 当前避让点没车  
                    //        var boolTarget = await TargetHaveRmsOrHaveTask(brc);
                    //        if (boolTarget == true)
                    //        {
                    //            //目标点有车或者有任务，则寻找下一个目标点
                    //            continue;
                    //        }
                    //        bestBr = br;
                    //        string Message = rms.rms_name + "通过最佳避让点的方法，获取到了：" + bestBr;
                    //        _logger.LogInformation(1,"GetBestBiRangLocal***最佳避让点****"+ Message);
                    //        break;
                    //    }
                    //}
                    if (brCells != null &&!string.IsNullOrEmpty(brCells))
                    {
                     
                        string[] birangCells = brCells.Split(';').Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        foreach (var br in birangCells)
                        {
                            if (string.IsNullOrEmpty(br))
                            {
                                continue;
                            }
                            //用内存值查询基本属性
                            var brc = com.GetCellFromZXY(br);
                          


                            //判断当前避让点的通道有没有任务（起点是这  终点是这的任务）， 当前避让点没车  
                            var boolTarget = await TargetHaveRmsOrHaveTask(brc);
                            if (boolTarget == true)
                            {
                                //目标点有车或者有任务，则寻找下一个目标点
                                continue;
                            }
                            allUsefulBRcell.Add(brc);
                        }
                    }

                    if (allUsefulBRcell.Count > 0 )
                    {
                        var brRequestContext = new PLogicAlgorithm.BrPointRequestContext { };

                        WCSCELL statrNode = com.GetCellFromZXY(rms.current_cell);
                        var brSelectResult = await pLogicAlgorithm.SelectBestBrCellAsync(
                        statrNode,
                        allUsefulBRcell,
                        rms.rms_id,
                        rms.current_layer,
                        preferredMaxSteps:20
                        );
                        if (brSelectResult !=null)
                        {
                            bestBr = brSelectResult.EndCell.cell_code;
                        }
                    }
                    




                }
                return bestBr;

            }
            catch (Exception ex)
            {

                _logger.LogInformation(1, "GetBestBiRangLocal****本车出库任务完成避让***异常****"+ex.Message);
               
            }
            return bestBr;
        }





        /// <summary>
        /// 获取货位的避让点位名称,根据货位的CellCodeWms  查询字典表中对应设置的避让点
        /// </summary>
        public string GetCellBRName(string cellCode)
        {
            var brCell = string.Empty;
            if (CellHaveWMSCellCode(cellCode, out brCell) == true)
            {
               // var cell = cellCommonRepository.GetCellFromZXY(cellCode).Result;
              //  return cell.cell_code_wms + "的避让点";
               return brCell + "的避让点";
            }
            return string.Empty;
        }



        /// <summary>
        /// 给一个货位，返回wms的坐标，即特殊点  站台编号
        /// </summary>
        public bool CellHaveWMSCellCode(string cellCode, out string cellCodeWms)
        {
            var cell = com.GetCellFromZXY(cellCode);
            if (cell != null)
            {
                if (string.IsNullOrEmpty(cell.cell_code_wms) == false)
                {
                    cellCodeWms = cell.cell_code_wms;
                    return true;
                }
            }
            cellCodeWms = string.Empty;
            return false;
        }

        /// <summary>
        /// 给一个坐标，返回该点位或者货位组 用货位表的内存查询的 固定属性是不变的
        /// </summary>
        public List<WCSCELL> GetSameGroupCell(WCSCELL cell)
        {
            List<WCSCELL> group = new();
            //所有的同组货位
            if (cell.cell_type == 1)
            {
                group = com.allCell.Where(a => a.group_cell == cell.group_cell).ToList();
                return group;
            }
            else
            {
                group.Add(cell);
                return group;
            }
        }


        /// <summary>
        /// 给一个坐标，返回该点位或者货位组是否有车，或货位组有任务
        /// </summary>
        public async Task <bool> TargetHaveRmsOrHaveTask(WCSCELL targetCell)
        {
            try
            {
                if (targetCell == null)
                {
                    return true;
                }
                //所有同组货位的坐标
                var groupCellCode = GetSameGroupCell(targetCell).Select(a => a.cell_code ).Distinct();
               // string result = string.Join(", ", groupCellCode);
                //取出车表信息
                //var _haveCar = await rmsvehiclesRepository.GetRMS();
                //var haveCar = _haveCar.AsQueryable().Where(a => groupCellCode.Contains(a.current_cell)).Count();
                foreach (var code in groupCellCode)
                {
                    if (code == null)
                    {
                        continue;
                    }
                    var haveCar = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(code);

                    //车表有车
                    if (haveCar.Count() > 0)
                    {
                        //有车
                        return true;
                    }

                    //var _haveTask = await irmstaskRepository.GetDevices();
                    //var haveTask = _haveTask.AsQueryable().Where(a => groupCellCode.Contains(a.Start_cell) || groupCellCode.Contains(a.End_Cell)).Count();
                    var haveTask = await irmstaskRepository.GetAllTaskSameGroup(code);
                    if (haveTask.Count() > 0)
                    {
                        //有任务
                        return true;
                    }
                }
                return false;
            }
            catch (Exception ex)
            {

                string Message = ex.Message + ex.StackTrace;
                _logger.LogInformation(1,"TargetHaveRmsOrHaveTask****异常" + Message );
                return true;
            }
        }
        public async Task<(bool Evaded, bool WaitForBusy)> TryBatchIdleEvasionAsync(
    RMSTasks task,
    IReadOnlyCollection<string> blockRmsNames,
    string requestInstrStartCell,
    string requestInstrEndCell,
    string requestLockedCell,
    string referenceCellCode = null)
        {
            if (task == null || blockRmsNames == null || blockRmsNames.Count == 0)
                return (false, false);

            var self = task.Rms_no.ToString();
            var idle = new List<(string Name, string CurrentCell)>();
            var waitForBusy = false;

            foreach (var name in blockRmsNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.Equals(name, self, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!int.TryParse(name, out int rmsId))
                    continue;

                // Update KUn 9.5 挡路车正在主动避让时暂不撵，等待其 task100 生成
                if (await ShouldSkipPassiveForActiveOutboundAsync(name))
                {
                    waitForBusy = true;
                    continue;
                }

                var tasks = await irmstaskRepository.GetCurrentVehicleTask(rmsId);
                if (tasks?.Any() == true)
                {
                    waitForBusy = true;
                    continue;
                }

                var car = await rmsvehiclesRepository.GetRmsVehicle(rmsId);
                idle.Add((name, car?.current_cell ?? string.Empty));
            }

            if (idle.Count == 0)
                return (false, waitForBusy);

            idle.Sort((a, b) => CompareBlockerPriority(a, b, referenceCellCode));

            foreach (var (name, _) in idle)
            {
                if (await IdleRmsEvasionTask(task, name, requestInstrStartCell, requestInstrEndCell, requestLockedCell))
                    return (true, waitForBusy);
            }

            var first = idle[0].Name;
            if (await BidirectionalDeath(task, first, requestInstrStartCell, requestInstrEndCell, requestLockedCell))
                return (true, waitForBusy);

            return (false, waitForBusy);
        }
        private static int CompareBlockerPriority(
            (string Name, string CurrentCell) a,
            (string Name, string CurrentCell) b,
            string referenceCellCode)
        {
            if (string.IsNullOrEmpty(referenceCellCode))
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);

            var refCell = referenceCellCode;
            int da = ManhattanToRef(a.CurrentCell, refCell);
            int db = ManhattanToRef(b.CurrentCell, refCell);
            int cmp = da.CompareTo(db);
            return cmp != 0 ? cmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
        }
        private static int ManhattanToRef(string cellCode, string refCode)
        {
            if (string.IsNullOrEmpty(cellCode) || string.IsNullOrEmpty(refCode))
                return int.MaxValue;
            var parts = cellCode.Split('-');
            var refParts = refCode.Split('-');
            if (parts.Length < 3 || refParts.Length < 3)
                return int.MaxValue;
            if (!int.TryParse(parts[1], out int x) || !int.TryParse(parts[2], out int y)
                || !int.TryParse(refParts[1], out int rx) || !int.TryParse(refParts[2], out int ry))
                return int.MaxValue;
            return Math.Abs(x - rx) + Math.Abs(y - ry);
        }
        /// <summary>
        /// Update  KUn 9.3 并行预加载 -》快速筛选-》最多8次A* -》近中远 ：他车当前/下段locked 加权重叠
        /// </summary>
        /// <param name="rmsCar"></param>
        /// <param name="endCell"></param>
        /// <param name="stackBirangCells"></param>
        /// <param name="nearMaxSteps"></param>
        /// <param name="midMaxSteps"></param>
        /// <param name="heatSpreadTolerance"></param>
        /// <param name="maxRouteEvaluateCount"></param>
        /// <returns></returns>
        //public async Task<string> SelectActiveOutboundEvasionByHeatPoolAsync
        //    (
        //    Rms_vehicles rmsCar,
        //    WCSCELL endCell,
        //    string[] stackBirangCells,
        //    int nearMaxSteps = 8,
        //    int midMaxSteps = 15,
        //    int heatSpreadTolerance = 4,
        //    int maxRouteEvaluateCount = 8)
        //{
        //    if (rmsCar == null)
        //    {
        //        return string.Empty;
        //    }
        //    var startNode = com.GetCellFromZXY(rmsCar.current_cell);
        //    if (startNode == null)
        //    {
        //        return string.Empty;
        //    }

        //    var ctx = await LoadActiveOutboundContextAsync(rmsCar, startNode.f_z); //并行加载层内上下文
        //    var candidtates = CollectActiveOutboundCadidates(rmsCar, stackBirangCells, ctx); //收集可用候选
        //    if (candidtates.Count == 0)
        //    {
        //        return string.Empty;
        //    }
        //    var ranked = RankActiveOutboundForRouteEval(startNode, endCell, candidtates, ctx); //A* 前快速预排序
        //    var evaluated = new List<ActiveOutboundEval>(Math.Min(maxRouteEvaluateCount, ranked.Count)); //评结果列表
        //    int minZoneHeat = int.MaxValue;      //本批最低 zoneHeat （用于相对评分）

        //    foreach (var candidate in ranked.Take(maxRouteEvaluateCount))  //仅对预筛靠前的候选 A*
        //    {
        //        var route = await pLogicAlgorithm.GetBRRouteNodeAsync(startNode, candidate, rmsCar.rms_id, ctx.Locker);//算路
        //        if (route == null || route.Count == 0)  //路不通
        //        {
        //            continue;   //跳过
        //        }

        //        int zoneHeat = SumActiveOutboundZoneHeat(candidate, ctx.Locker, ctx.Layer);  //终点邻域热度
        //        minZoneHeat = Math.Min(minZoneHeat, zoneHeat);  //更新本批最低热度
        //        var (congestion, overlapCur, overlapNext) = ScoreActiveOutboundRoyte(route, ctx);// 路径评分
        //        var eval = new ActiveOutboundEval   //组装评估项
        //        {
        //            Cell = candidate,    //侯选货位
        //            PathSteps = route.Count,   //路径步数
        //            ZoneHeat = zoneHeat,  //终点热度
        //            RouteCongestion = congestion,  //路径拥堵
        //            OverlapCur = overlapCur, //当前段重叠
        //            OverlapNext = overlapNext, // 下段重叠
        //            Ring = ClassifyActiveOutboundRing(route.Count, nearMaxSteps, midMaxSteps) //近/中/远圈
        //        };

        //        evaluated.Add(eval);
        //        if (eval.Ring == ActiveOutboundRing.Near && overlapCur == 0 && overlapNext == 0 && congestion <= 5)
        //        {
        //            int batchMinHeat = evaluated.Min(e => e.ZoneHeat);  // 本批已评估的最低热度
        //            if (zoneHeat <= batchMinHeat + 2)   //当前点足够冷
        //            {
        //                break;   // 不在继续A*
        //            }
        //        }

        //    }

        //    if (evaluated.Count == 0)  //全部候选路不通
        //    {
        //        return string.Empty;
        //    }

        //    if (minZoneHeat == int.MaxValue)  //兜底：未更新过min
        //    {
        //        minZoneHeat = evaluated.Min(e => e.ZoneHeat);
        //    }

        //    var selected = PickActiveOutboundEval(evaluated, minZoneHeat, heatSpreadTolerance); //近/中/远 池择忧
        //    if (selected == null) //未选出
        //    {
        //        return string.Empty;
        //    }
        //    _logger.LogInformation(1, "SelectActiveOutboundEvasionByHeatPoolAsync****车={Rms} 出库口 ={Out} 选中 ={Cell} 圈 = {Ring} 步数 ={Steps} 热度 = {Heat} 拥堵 ={Cong}  重叠当前 = {Cur}  重叠下段 ={Next} 评分 ={Score} 评估 = {Eval}/{Cand}",
        //        rmsCar.rms_name, endCell?.cell_code ?? "-", selected.Cell.cell_code, selected.Ring,
        //        selected.PathSteps, selected.ZoneHeat, selected.RouteCongestion, selected.OverlapCur
        //        , selected.OverlapNext, selected.GetScore(minZoneHeat), evaluated.Count, candidtates.Count
        //        );
        //    return selected.Cell.cell_code;//返回选中货位编码
        //}
        /// <summary>
        /// Update KUn 9.5 热度预筛 + 最多3候选批量A*，取路径重叠最少；同出库口预占互斥。
        /// </summary>
        public async Task<string> SelectActiveOutboundEvasionByHeatPoolAsync(
            Rms_vehicles rmsCar,
            WCSCELL endCell,
            string[] stackBirangCells)
        {
            if (rmsCar == null)
                return string.Empty;

            var startNode = com.GetCellFromZXY(rmsCar.current_cell);
            if (startNode == null)
                return string.Empty;

            var outletKey = GetOutletKey(endCell);
            var ctx = await LoadActiveOutboundContextAsync(rmsCar, startNode.f_z, outletKey);
            var candidates = CollectActiveOutboundCandidates(rmsCar, stackBirangCells, ctx);
            if (candidates.Count == 0)
                return string.Empty;

            var ranked = RankActiveOutboundForRouteEval(startNode, endCell, candidates, ctx);
            const int maxPathTry = 3;
            int tryCount = Math.Min(maxPathTry, ranked.Count);
            var topCandidates = ranked.GetRange(0, tryCount);

            var routes = await pLogicAlgorithm.GetBRRouteNodesBatchAsync(
                startNode, topCandidates, rmsCar.rms_id, ctx.Locker);

            WCSCELL selected = null;
            int bestOverlapScore = int.MaxValue;
            int evalCount = 0;

            for (int i = 0; i < topCandidates.Count; i++)
            {
                var route = routes[i];
                if (route == null || route.Count == 0)
                    continue;

                evalCount++;
                var (overlapCur, overlapNext) = ScoreActiveOutboundRoute(route, ctx);
                int overlapScore = overlapCur * 5 + overlapNext * 3;
                if (selected == null || overlapScore < bestOverlapScore)
                {
                    selected = topCandidates[i];
                    bestOverlapScore = overlapScore;
                }

                if (overlapCur == 0 && overlapNext == 0)
                    break;
            }

            selected ??= ranked[0];
            if (selected == null)
                return string.Empty;

            _logger.LogInformation(
                "SelectActiveOutboundEvasionByHeatPool****Update KUn 9.5****车={Rms} 出库口={Out} 选中={Cell} 候选={Cand} A*评估={Eval}/{Try} 重叠分={Overlap}",
                rmsCar.rms_name, endCell?.cell_code ?? "-", selected.cell_code, candidates.Count, evalCount, tryCount, bestOverlapScore);

            return selected.cell_code;
        }    /// <summary>Update KUn 9.5 统计候选路径与他车当前/下一段锁定重叠，越小越优。</summary>
        private static (int OverlapCur, int OverlapNext) ScoreActiveOutboundRoute(
            List<Node> route, ActiveOutboundContext ctx)
        {
            if (route == null || route.Count == 0)
                return (0, 0);

            int overlapCur = 0, overlapNext = 0;
            var locker = ctx.Locker;
            bool hasLocker = locker != null && locker.Count > 0;

            foreach (var node in route)
            {
                string code = ctx.LayerPrefix + FormatCellCoordSuffix(node.X, node.Y);
                int weight = 1;
                if (hasLocker && locker.TryGetValue(code, out int w))
                    weight = Math.Max(w, 1);

                if (ctx.OtherCurRoute.Contains(code))
                    overlapCur += Math.Max(weight, 3);
                if (ctx.OtherNextRoute.Contains(code))
                    overlapNext += Math.Max(weight, 2);
            }

            return (overlapCur, overlapNext);
        }
        private static string FormatCellCoordSuffix(int x, int y) =>
    $"{x:D2}-{y:D2}";
        private List<WCSCELL> CollectActiveOutboundCandidates(
           Rms_vehicles rmsCar, string[] stackBirangCells, ActiveOutboundContext ctx)
        {
            var unique = new Dictionary<string, WCSCELL>(StringComparer.OrdinalIgnoreCase);
            IEnumerable<string> codes = stackBirangCells ?? Array.Empty<string>();

            var brConfig = GetCellBRName(rmsCar.current_cell);
            if (!string.IsNullOrEmpty(brConfig))
            {
                var dictCells = com.GetDictValue(brConfig);
                if (dictCells != null)
                    codes = codes.Concat(dictCells.Split(';'));
            }

            foreach (var code in codes)
            {
                if (string.IsNullOrWhiteSpace(code))
                    continue;
                var cell = com.GetCellFromZXY(code);
                if (cell == null || unique.ContainsKey(cell.cell_code))
                    continue;
                if (!IsActiveOutboundCandidate(cell, ctx))
                    continue;
                unique[cell.cell_code] = cell;
            }

            return unique.Values.ToList();
        }
        private static ActiveOutboundEval PickActiveOutboundEval(List<ActiveOutboundEval> evaluated, int minZoneHeat, int tolerance)
        {
            var buckets = new List<ActiveOutboundEval>[3];  //0 近 1 中 2 远
            for (int i = 0; i < 3; i++)  //初始化三桶
            {
                buckets[i] = new List<ActiveOutboundEval>();
            }
            foreach (var e in evaluated)  //按圈分桶
            {
                buckets[(int)e.Ring].Add(e);
            }
            for (int i = 0; i < 3; i++)

                buckets[i].Sort((a, b) =>
                {
                    int cmp = a.GetScore(minZoneHeat).CompareTo(b.GetScore(minZoneHeat)); //综合分忧先
                    if (cmp != 0)
                    {
                        return cmp;
                    }
                    cmp = a.OverlapCur.CompareTo(b.OverlapCur); //当前重叠次之
                    if (cmp != 0)
                    {
                        cmp = a.OverlapNext.CompareTo(b.OverlapNext); //下段重叠在次
                    }
                    return cmp != 0 ? cmp : a.PathSteps.CompareTo(b.PathSteps);  //步数最后

                });
            int ScoreMin(List<ActiveOutboundEval> list) => list.Count > 0 ? list[0].GetScore(minZoneHeat) : int.MinValue; //桶内最优分
            int midMin = ScoreMin(buckets[1]); //中圈最低分
            int farMin = ScoreMin(buckets[2]);  //远圈最低分
            var bestNear = buckets[0].Count > 0 ? buckets[0][0] : null;  //近圈最优分   
            if (bestNear != null)
            {
                int nearScore = bestNear.GetScore(minZoneHeat);  //近圈最忧分
                bool ok = midMin != int.MaxValue ? nearScore <= midMin + tolerance : farMin != int.MinValue && nearScore <= farMin + tolerance;
                return bestNear;
            }
            var bestMid = buckets[1].Count > 0 ? buckets[1][0] : null; //中圈最优
            if (bestMid != null && (farMin == int.MinValue || bestMid.GetScore(minZoneHeat) <= farMin + tolerance))  //中圈可接受
            {
                return bestMid;
            }
            return buckets[2].Count > 0 ? buckets[2][0] : null;
        }

        private static ActiveOutboundRing ClassifyActiveOutboundRing(int steps, int nearMax, int midMax) =>
            steps <= nearMax ? ActiveOutboundRing.Near : steps <= midMax ? ActiveOutboundRing.Mid : ActiveOutboundRing.Far;
        //private sealed class ActiveOutboundContext
        //{
        //    public int Layer { get; init; }                       //层号
        //    public Dictionary<string, int> Locker { get; init; }   //层内货位拥堵系数
        //    public HashSet<string> Blocked { get; init; }        //不可停货位（含同组展开）
        //    public HashSet<string> OtherCurRoute { get; init; }     //他车   instr locked  格集合
        //    public HashSet<string> OtherNextRoute { get; init; }   // 他车下一段  instr locked 格集合

        //    public string CannotGo { get; init; }         // 字典：不能停车

        //    public string CannotGoCharge { get; init; }  //字典 ：充电位

        //}
        private sealed class ActiveOutboundContext
        {
            public int Layer { get; init; }
            public string LayerPrefix { get; init; }
            public Dictionary<string, int> Locker { get; init; }
            public HashSet<string> Blocked { get; init; }
            public HashSet<string> OtherCurRoute { get; init; }
            public HashSet<string> OtherNextRoute { get; init; }
            public HashSet<string> ForbiddenStop { get; init; }
            public HashSet<string> ForbiddenCharge { get; init; }
        }




        private static (int Congestion, int OverlapCur, int OverlapNext) ScoreActiveOutboundRoyte(List<Node> route, ActiveOutboundContext ctx)
        {
            if (route == null || route.Count == 0)  //空路径
            {
                return (0, 0, 0);
            }
            int congestion = 0, overlapCur = 0, overlapNext = 0;    //三项累加器

            var locker = ctx.Locker;     //拥堵系数表

            bool hasLocker = locker != null && locker.Count > 0; //是否有系数
            foreach (var node in route)   //遍历路径每个节点
            {
                string code = FormatCellCode(ctx.Layer, node.X, node.Y);  //节点货格编码
                int weight = 1;  //默认权重
                if (hasLocker && locker.TryGetValue(code, out int w))
                {
                    weight = Math.Max(w, 1);   //至少为1
                    congestion += weight;
                }
                if (ctx.OtherCurRoute.Contains(code))   //落在他车当前段
                {
                    overlapCur += Math.Max(weight, 3);

                }
                if (ctx.OtherCurRoute.Contains(code))
                {
                    overlapNext += Math.Max(weight, 2);  //加权重叠
                }



            }
            return (congestion, overlapCur, overlapNext);  //返回三项评分
        }
        /// <summary>
        /// 计算货位 5 X 5 邻域内的zoneHeat 
        /// </summary>
        /// <param name="cell"></param>
        /// <param name="locker"></param>
        /// <param name="layer"></param>
        /// <returns></returns>
        private static int SumActiveOutboundZoneHeat(WCSCELL cell, Dictionary<string, int> locker, int layer)
        {
            if (locker == null || locker.Count == 0 || cell == null) //无系数或无货位
            {
                return 0;
            }
            int sum = 0;//热度累加
            for (int dx = -2; dx <= 3; dx++)  //x方向 +- 2
            {
                for (int dy = -2; dy <= 3; dy++)   //y 方向 +-2
                {
                    if (locker.TryGetValue(FormatCellCode(layer, cell.f_x + dx, cell.f_y = dy), out int w)) //邻域格系数
                    {
                        sum += w; //累加

                    }
                }
            }
            return sum;
        }
        private static string FormatCellCode(int layer, int x, int y) => $"{layer:D2}-{x:D2}-{y:D2}";
        //private async Task<ActiveOutboundContext> LoadActiveOutboundContextAsync(
        // Rms_vehicles rmsCar, int layer)
        //{
        //    //var busyTask = await irmstaskRepository.GetAllBusyTasK(layer); //层内busy 任务
        //    //var layerCarsTask = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(layer); //层内车辆
        //    //var locerTask = await pLogicAlgorithm.getCoefficient(layer); //
        //    var  busyTask =  irmstaskRepository.GetAllBusyTasK(layer); //层内busy 任务
        //    var layerCarsTask =  rmsvehiclesRepository.GetCurrentLayerRmsVehicle(layer); //层内车辆
        //    var locerTask =  pLogicAlgorithm.getCoefficient(layer); //
        //    var routesTask =  LoadOtherVehicleRouteCellsAsync(layer, rmsCar.rms_id, rmsCar.rms_name); //其他车路线
        //    await Task.WhenAll(busyTask, layerCarsTask, locerTask, routesTask); //并行等待
        //    var self = rmsCar.rms_name;
        //    var seedBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase); //占用种子集合
        //    foreach (var car in await layerCarsTask)
        //    {
        //        if (!string.Equals(car.rms_name, self, StringComparison.InvariantCultureIgnoreCase) && !string.IsNullOrEmpty(car.current_cell))
        //        {
        //            seedBlocked.Add(car.current_cell);//标记占用
        //        }
        //    }

        //    foreach (var t in await busyTask)
        //    {
        //        if (string.Equals(t.Rms_no.ToString(), self, StringComparison.OrdinalIgnoreCase)) //本车任务
        //        {
        //            continue;
        //        }
        //        if (!string.IsNullOrEmpty(t.End_Cell)) // 任务终点
        //        {
        //            seedBlocked.Add(t.End_Cell);
        //        }
        //        if (!string.IsNullOrEmpty(t.Start_cell))//任务起点
        //        {
        //            seedBlocked.Add(t.Start_cell);
        //        }
        //    }
        //    var (otherCur, otherNext) =await routesTask; // 他车当前/下短路线格
        //    return new ActiveOutboundContext
        //    {
        //        Layer = layer,       //层号
        //        Locker =await locerTask, //拥堵系数
        //        Blocked = ExpandActiveOutboundBlockedCells(seedBlocked),   //占用 + 同组展开
        //        OtherCurRoute = otherCur,
        //        OtherNextRoute = otherNext,
        //        CannotGo = com.GetDictValue("不能停车") ?? string.Empty, //充电位字典

        //    };
        //}
        // Update KUn 9.5 串行加载层内上下文（避免同 Scope 共享 IDbContext 并行访问）；instr 只查一次
        private async Task<ActiveOutboundContext> LoadActiveOutboundContextAsync(
            Rms_vehicles rmsCar, int layer, string outletKey)
        {
            var busyTasks = await irmstaskRepository.GetAllBusyTasK(layer)
                ?? Enumerable.Empty<RMSTasks>();
            var layerCars = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(layer)
                ?? Enumerable.Empty<Rms_vehicles>();
            var instrList = irmInstructionsRepository != null
                ? await irmInstructionsRepository.GetInstructionsListByLockedCell(layer)
                : new List<Rms_instructions>();

            var locker = BuildLockerFromInstructions(instrList, com);
            var (otherCur, otherNext) = BuildOtherVehicleRoutesFromInstructions(
                instrList, rmsCar.rms_id, rmsCar.rms_name);

            var self = rmsCar.rms_name;
            var seedBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var car in layerCars)
            {
                if (!string.Equals(car.rms_name, self, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(car.current_cell))
                    seedBlocked.Add(car.current_cell);
            }

            foreach (var t in busyTasks)
            {
                if (string.Equals(t.Rms_no.ToString(), self, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(t.End_Cell))
                    seedBlocked.Add(t.End_Cell);
                if (!string.IsNullOrEmpty(t.Start_cell))
                    seedBlocked.Add(t.Start_cell);
            }

            var blocked = ExpandActiveOutboundBlockedCells(seedBlocked);
            MergeOutletReservationsIntoBlocked(outletKey, blocked);

            return new ActiveOutboundContext
            {
                Layer = layer,
                LayerPrefix = $"{layer:D2}-",
                Locker = locker,
                Blocked = blocked,
                OtherCurRoute = otherCur,
                OtherNextRoute = otherNext,
                ForbiddenStop = ParseForbiddenCellSet(com.GetDictValue("不能停车")),
                ForbiddenCharge = ParseForbiddenCellSet(com.GetDictValue("AllChargingPositions"))
            };
        }
        private static HashSet<string> ParseForbiddenCellSet(string raw)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(raw))
                return set;
            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var c = part.Trim();
                if (c.Length > 0)
                    set.Add(c);
            }

            return set;
        }

        /// <summary>Update KUn 9.5 从同批 instr 提取他车当前/下一段锁定路径，供重叠评分。</summary>
        //private static (HashSet<string> Cur, HashSet<string> Next) BuildOtherVehicleRoutesFromInstructions(
        //    IList<Rms_instructions> instrList, int excludeRmsId, string excludeRmsName)
        //{
        //    var cur = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        //    var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        //    if (instrList == null || instrList.Count == 0)
        //        return (cur, next);

        //    var taskBuckets = new Dictionary<(int rmsNo, long taskNo), List<Rms_instructions>>();
        //    foreach (var instr in instrList)
        //    {
        //        if (instr.rms_no == excludeRmsId
        //            || string.Equals(instr.rms_no.ToString(), excludeRmsName, StringComparison.OrdinalIgnoreCase)
        //            || instr.status is -1 or 999 or 900)
        //            continue;

        //        var key = (instr.rms_no, instr.task_no);
        //        if (!taskBuckets.TryGetValue(key, out var bucket))
        //        {
        //            bucket = new List<Rms_instructions>(4);
        //            taskBuckets[key] = bucket;
        //        }

        //        bucket.Add(instr);
        //    }

        //    foreach (var bucket in taskBuckets.Values)
        //    {
        //        bucket.Sort((a, b) => a.instructions_no.CompareTo(b.instructions_no));
        //        var current = bucket.Find(i => i.status is 1 or 2)
        //                     ?? bucket.Find(i => i.status == 0);
        //        if (current == null)
        //            continue;

        //        AppendInstrLocked(cur, current);
        //        var nextInstr = bucket.Find(i => i.instructions_no > current.instructions_no);
        //        if (nextInstr != null)
        //            AppendInstrLocked(next, nextInstr);
        //    }

        //    return (cur, next);
        //}


        /// <summary>Update KUn 9.5 从同批 instr 提取他车当前/下一段锁定路径，供重叠评分。</summary>
        private static (HashSet<string> Cur, HashSet<string> Next) BuildOtherVehicleRoutesFromInstructions(
            IList<Rms_instructions> instrList, int excludeRmsId, string excludeRmsName)
        {
            var cur = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (instrList == null || instrList.Count == 0)
                return (cur, next);

            var taskBuckets = new Dictionary<(int rmsNo, long taskNo), List<Rms_instructions>>();
            foreach (var instr in instrList)
            {
                if (instr.rms_no == excludeRmsId
                    || string.Equals(instr.rms_no.ToString(), excludeRmsName, StringComparison.OrdinalIgnoreCase)
                    || instr.status is -1 or 999 or 900)
                    continue;

                var key = (instr.rms_no, instr.task_no);
                if (!taskBuckets.TryGetValue(key, out var bucket))
                {
                    bucket = new List<Rms_instructions>(4);
                    taskBuckets[key] = bucket;
                }

                bucket.Add(instr);
            }

            foreach (var bucket in taskBuckets.Values)
            {
                bucket.Sort((a, b) => a.instructions_no.CompareTo(b.instructions_no));
                var current = bucket.Find(i => i.status is 1 or 2)
                             ?? bucket.Find(i => i.status == 0);
                if (current == null)
                    continue;

                AppendInstrLocked(cur, current);
                var nextInstr = bucket.Find(i => i.instructions_no > current.instructions_no);
                if (nextInstr != null)
                    AppendInstrLocked(next, nextInstr);
            }

            return (cur, next);
        }



        private static void AppendInstrLocked(HashSet<string> target, Rms_instructions instr)
        {
            AppendLockedCells(target, instr.locked_cell);
            if (!string.IsNullOrEmpty(instr.Cache_locked_cell) && instr.Cache_locked_cell != "-")
                AppendLockedCells(target, instr.Cache_locked_cell);
        }







        /// <summary>Update KUn 9.5 单次 instr 查询构建 locker，供主动选点 A* 复用。</summary>
        private static Dictionary<string, int> BuildLockerFromInstructions(
            IList<Rms_instructions> instrList, CommonOption commonOption)
        {
            var locked = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (instrList == null || instrList.Count == 0)
                return locked;

            var safetyDoor = commonOption.GetDictValue("安全门站台") ?? string.Empty;
            foreach (var instruction in instrList)
            {
                var willlocked = instruction.locked_cell;
                if (instruction.Cache_locked_cell != null && !string.Equals("-", instruction.Cache_locked_cell))
                    willlocked += instruction.Cache_locked_cell;

                foreach (var cell in (willlocked ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (string.IsNullOrWhiteSpace(cell))
                        continue;
                    var c = cell.Trim();
                    int add = !string.IsNullOrEmpty(safetyDoor) && safetyDoor.Contains(c) ? 10 : 1;
                    locked[c] = locked.TryGetValue(c, out int count) ? count + add : add;
                }
            }

            return locked;
        }


        private HashSet<string> ExpandActiveOutboundBlockedCells(HashSet<string> seed)
        {
            var blocked = new HashSet<string>(seed, StringComparer.OrdinalIgnoreCase);//复制种子
            foreach (var code in seed)
            {
                var cell = com.GetCellFromZXY(code);
                if (cell == null)
                {
                    continue;
                }
                foreach (var g in com.GetGroupCell(cell))  //同组货位
                {
                    if (!string.IsNullOrEmpty(g?.cell_code))  //有效编码
                    {
                        blocked.Add(g.cell_code);    //整组标记不可停

                    }
                }
            }
            return blocked;
        }
        private async Task<(HashSet<string> Cur, HashSet<string> Next)> LoadOtherVehicleRouteCellsAsync
    (int layer, int excludeRmsId, string excludeRmsName)
        {
            var cur = new HashSet<string>(StringComparer.OrdinalIgnoreCase); //当前段路线格
            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase); //下一段路线格
            if (irmInstructionsRepository == null)
            {
                return (cur, next);

            }

            var groups = (await irmInstructionsRepository.GetInstructionsListByLockedCell(layer)).Where(i => i.rms_no != excludeRmsId//层内有locked 的instr
            && !string.Equals(i.rms_no.ToString(), excludeRmsName, StringComparison.OrdinalIgnoreCase) //排除自己车
            && i.status is not (-1 or 999 or 900)) //排除无效状态
           .GroupBy(i => (i.rms_no, i.task_no));//按照车 + 大任务分组

            foreach (var taskGroup in groups)
            {
                var ordered = taskGroup.OrderBy(i => i.instructions_no).ToList();
                //按小任务号排序
                //优先：已发送 /执行中
                //否则：待发送
                var current = ordered.FirstOrDefault(i => i.status is 1 or 2) ?? ordered.FirstOrDefault(i => i.status == 0);
                if (current == null)
                {
                    continue;
                }
                AppendInstrLoced(cur, current);  //当前段locked 入集合
                var nxt = ordered.FirstOrDefault(i => i.instructions_no > current.instructions_no);//下一段
                if (nxt != null)
                {
                    AppendInstrLoced(next, nxt);  //下一段   locked 入集合
                }
            }
            return (cur, next);
        }



        private static void AppendInstrLoced(HashSet<string> target, Rms_instructions instr)
        {

            AppendLockedCells(target, instr.locked_cell);
            if (!string.IsNullOrEmpty(instr.Cache_locked_cell) && instr.Cache_locked_cell != "-")
            {
                AppendLockedCells(target, instr.Cache_locked_cell);

            }


        }
        private static void AppendLockedCells(HashSet<string> target, string lockedCellStr)
        {
            if (lockedCellStr == null)
            {
                return;
            }
            foreach (var cell in lockedCellStr.Split(';', StringSplitOptions.RemoveEmptyEntries)) // 按：拆分
            {
                if (!string.IsNullOrWhiteSpace(cell))   //非空白
                {
                    target.Add(cell.Trim());            //去空格后加入
                }
            }

        }
        /// <summary>
        ///避让距离圈 ：近圈（0）  中圈（0） 远圈（0）
        /// </summary>
        private enum ActiveOutboundRing { Near = 0, Mid = 1, Far = 2 }

        private sealed class ActiveOutboundEval
        {
            public WCSCELL Cell { get; init; }  //候选货位
            public int PathSteps { get; init; } //A*路径部署
            public int ZoneHeat { get; init; } //终点 5 x 5 邻域热度

            public int RouteCongestion { get; init; } //路径沿途拥堵系数累加

            public int OverlapCur { get; init; } //与他车（下一段） locked 重叠加权
            public int OverlapNext { get; init; } //与他车（下一段） locked 重叠加权
            public ActiveOutboundRing Ring { get; init; }  //近中 远圈分类

            //综合评分  越低越优先（含相对热度）
            public int GetScore(int minZoneHeat) =>      //终点据对热度
                ZoneHeat * 2                              //同批侯选相对热度惩罚
                + Math.Max(0, ZoneHeat - minZoneHeat) * 3        //同批候选相对热度惩罚
                + RouteCongestion * 3                       //路线拥堵
                + OverlapCur * 5                                //当前段路线重叠     
                + OverlapNext * 3;                            //下一段路线重叠

        }





        private List<WCSCELL> CollectActiveOutboundCadidates(Rms_vehicles rmsCar, string[] stackBirangCells, ActiveOutboundContext ctx)
        {

            var unique = new Dictionary<string, WCSCELL>(StringComparer.OrdinalIgnoreCase);   //去重字典
            IEnumerable<string> codes = stackBirangCells ?? Array.Empty<string>();   //stack 避让点
            var brConfig = GetCellBRName(rmsCar.current_cell);  //当前位置对应字典名
            if (!string.IsNullOrEmpty(brConfig))
            {
                var dictCells = com.GetDictValue(brConfig);  //读字典避让点
                if (dictCells == null)
                {
                    codes = codes.Concat(dictCells.Split(';'));  //合并stack + 字典
                }
            }

            foreach (var code in codes)  //遍历所有编码
            {
                if (string.IsNullOrEmpty(code))  //跳过空
                {
                    continue;
                }
                var cell = com.GetCellFromZXY(code);
                if (cell == null || unique.ContainsKey(cell.cell_code))  //无效或已经存在
                {
                    continue;

                }
                if (!IsActiveOutboundCandidate(cell, ctx))  //不可用
                {
                    continue;
                }
                unique[cell.cell_code] = cell;   //加入候选
            }



            return unique.Values.ToList(); //返回候选列表



        }





        //private static bool IsActiveOutboundCandidate(WCSCELL cell, ActiveOutboundContext ctx)
        //{
        //    if (cell?.cell_type != 1 || ctx.Blocked.Contains(cell.cell_code))   //非货位或已被占/同组占
        //    {
        //        return false;
        //    }
        //    if (!string.IsNullOrEmpty(ctx.CannotGo) && ctx.CannotGo.Contains(cell.cell_code)) //禁停
        //    {
        //        return false;
        //    }
        //    if (!string.IsNullOrEmpty(ctx.CannotGoCharge) && ctx.CannotGoCharge.Contains(cell.cell_code)) //充电位
        //    {
        //        return false;
        //    }
        //    return true;   //可用
        //}

        private static bool IsActiveOutboundCandidate(WCSCELL cell, ActiveOutboundContext ctx)
        {
            if (cell?.cell_type != 1 || ctx.Blocked.Contains(cell.cell_code))
                return false;
            if (ctx.ForbiddenStop.Contains(cell.cell_code))
                return false;
            if (ctx.ForbiddenCharge.Contains(cell.cell_code))
                return false;
            return true;
        }



        private static List<WCSCELL> RankActiveOutboundForRouteEval(WCSCELL start, WCSCELL endCell, List<WCSCELL> candidates, ActiveOutboundContext ctx)
        {
            int sx = start.f_x, sy = start.f_y;   //本车坐标
            bool hasOut = endCell != null;
            int ox = endCell?.f_x ?? 0, oy = endCell?.f_y ?? 0; //出库口坐标
            return candidates.Select(c =>
            {
                int manhattan = Math.Abs(c.f_x - sx) + Math.Abs(c.f_y - sy);  //曼哈顿距离
                int zoneHeat = SumActiveOutboundZoneHeat(c, ctx.Locker, ctx.Layer); //终点任务
                int quick = zoneHeat * 2 + manhattan;   //基础快速分
                if (ctx.OtherCurRoute.Contains(c.cell_code)) //终点在他车当前段
                {
                    quick += 20;   //重罚
                }
                if (ctx.OtherNextRoute.Contains(c.cell_code))
                {
                    quick += 10;//中罚
                }
                if (hasOut)
                {
                    int disOut = Math.Abs(c.f_x - ox) + Math.Abs(c.f_y - oy); // 离出口距离
                    if (disOut <= 2)   //仍贴在出库口旁
                    {
                        quick += 8;
                    }
                }
                return (Cell: c, Quick: quick);  //候选 + 快速分
            }).OrderBy(x => x.Quick)  //快速分升序
            .Select(x => x.Cell)    //只取货位
            .ToList();   //返回排序列表


        }




        /// <summary>
        /// 前
        /// </summary>
        /// <param name="task"></param>
        /// <param name="rmsNo"></param>
        /// <param name="requestInstrStartCell"></param>
        /// <param name="requestInstrEndCell"></param>
        /// <param name="requestLockedCell"></param>
        /// <param name="maxSearchSteps"></param>
        /// <param name="maxCandidates"></param>
        /// <returns></returns>
        public async Task<bool> BidirectionalDeadlockGraphEvasionTask
        (
           RMSTasks task,
           string rmsNo,
           string requestInstrStartCell = null,
           string requestInstrEndCell = null,
           string requestLockedCell = null,
           int maxSearchSteps = 25,
           int maxCandidates = 32

        )
        {
            try
            {
                if (string.IsNullOrEmpty(rmsNo))
                {
                    _logger.LogInformation(1, "BidirectionalDeadlockGraphEvasionTask****Update KUn 5.3****避让车号为空");
                    return false;
                }

                var rmsCar = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(rmsNo));
                if (rmsCar == null)
                {
                    _logger.LogInformation(1, "BidirectionalDeadlockGraphEvasionTask****Update KUn 5.3****未查到避让车辆" + rmsNo);
                    return false;
                }
                if (await com.CheckRmsAutoUseful(rmsNo, serviceProvider) == false)
                {
                    _logger.LogInformation(1, "BidirectionalDeadlockGraphEvasionTask****Update KUn 5.3****连接状态异常或货位类型配置错误" + rmsNo);
                    return false;
                }
                var startNode = com.GetCellFromZXY(rmsCar.current_cell);
                if (startNode == null)
                {
                    _logger.LogInformation(1, "BidirectionalDeadlockGraphEvasionTask****Update KUn 5.3****挡路车当前位置无效" + rmsCar.current_cell);
                    return false;
                }
                int layer = startNode.f_z;
                var curAllCell = await cellCommonRepository.GetAllCurCell(layer);
                var curAllLayerCar = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(layer);
                var spatialIndex = BuildSpatialIndex(curAllCell);
                var occupiedCells = new HashSet<string>(
                    curAllLayerCar.Where(v => !string.Equals(v.current_cell, rmsCar.current_cell, StringComparison.OrdinalIgnoreCase))
                    .Select(v => v.current_cell), StringComparer.OrdinalIgnoreCase
                    );
                var cannotGo = com.GetDictValue("不能停车") ?? string.Empty;
                var cannotGoCharge = com.GetDictValue("AllChargingPositions") ?? string.Empty;
                var taskLaterLockedCell = await pLogicAlgorithm.GetOneRmsLaterLockedCell(task.Rms_no.ToString()) ?? string.Empty;
                var candidates = CollectBrParkingCandidatesByBfs(
                    startNode,
                    spatialIndex,
                    occupiedCells,
                    taskLaterLockedCell,
                    cannotGo,
                    cannotGoCharge,
                    maxSearchSteps,
                    maxCandidates
                    );
                var configuredBr = await GetBestBiRangLocal(rmsCar);
                if (!string.IsNullOrEmpty(configuredBr))
                {
                    var cfgCell = com.GetCellFromZXY(configuredBr);
                    if (cfgCell != null && !candidates.Any(c => c.cell_code == cfgCell.cell_code))
                    {
                        candidates.Insert(0, cfgCell);
                    }
                }


                if (candidates.Count == 0)
                {
                    _logger.LogInformation(1, "BidirectionalDeadlockGraphEvasionTask****未找到候选避让点 任务 = {Task} 挡路车 = {Rms}@{Cell}",
                       task.pallet_barcode, rmsNo, rmsCar.current_cell);
                    return false;
                }

                var brRequestContext = new PLogicAlgorithm.BrPointRequestContext
                {
                    ConflictCellCode = rmsCar.current_cell,
                    RequestInstrStartCell = requestInstrStartCell,
                    RequestInstrEndCell = requestInstrEndCell,
                    RequestLockedCell = requestLockedCell

                };

                var brSelectResult = await pLogicAlgorithm.SelectBestBrCellAsync(
                    startNode,
                    candidates,
                    rmsCar.rms_id,
                    layer,
                    brRequestContext,
                    preferredMaxSteps: maxSearchSteps
                    );

                if (brSelectResult?.EndCell == null)
                {
                    _logger.LogInformation(1, "BidirectionalDeadlockGraphEvasionTask****路径择优失败 候选数 = {Count} 挡路车 = {Rms}@{Cell}",
                      candidates.Count, rmsNo, rmsCar.current_cell);
                    return false;
                }


                var endNode = brSelectResult.EndCell;
                var _rmsTaskRep = await irmstaskRepository.GetRmsTaskFromNo(Convert.ToInt32(rmsNo));
                string spencialArea = com.GetDictValue("出库物流线") ?? "None";
                var alreadHaceHuiKuTask = _rmsTaskRep.Where(a => spencialArea.Contains(a.Start_cell)).Count();
                if (alreadHaceHuiKuTask > 0)
                {
                    _logger.LogInformation(1, "BidirectionalDeadlockGraphEvasionTask****" + rmsNo + "已有回库任务，特定区域不生成避让");
                    return false;
                }
                if (await RmsHaveBRTask(rmsNo))
                {
                    return false;
                }
                var entity = new RMSTasks
                {
                    Task_no = await com.GetRmsTaskNo(serviceProvider),
                    Relative_task_no = -1,
                    Start_Device = task.Start_Device,
                    End_Device = task.End_Device,
                    Start_cell = endNode.cell_code,
                    End_Cell = endNode.cell_code,
                    Current_Cell = "_",
                    Rms_Id = rmsCar.rms_id,
                    Rms_no = Convert.ToInt32(rmsCar.rms_name),
                    pallet_barcode = rmsCar.rms_name,
                    status = 1, //已经选完车了
                    origin_pallet_barcode = task.pallet_barcode,
                    deal_flag = 0,
                    task_level = 0,
                    remark = "被动避让",
                    br_back = 0,
                    create_time = DateTime.Now,
                    task_kind = 100,
                    Start_Z = task.Start_Z,
                    End_Z = task.End_Z,
                    Error_SplitStatus = 0
                };
                var result = await irmstaskRepository.RMSInsertNewTask(entity);

                if (result)
                {
                    _logger.LogInformation(1, "BidirectionalDeadlockGraphEvasionTask****被动避让****车={RMS} {Start}->{End} 候选={Cand} 步数={Steps}",
                       rmsNo, startNode.cell_code, endNode.cell_code, candidates.Count, brSelectResult.Route?.Count);
                }
                return result;

            }
            catch (Exception ex)
            {
                return false;
            }


        }




        private static Dictionary<long, WCSCELL> BuildSpatialIndex(IList<WCSCELL> cells)
        {
            var index = new Dictionary<long, WCSCELL>(cells.Count);
            foreach (var cell in cells)
            {
                if (cell == null)
                {
                    continue;
                }
                index[BrCellKey(cell.f_z, cell.f_x, cell.f_y)] = cell;
            }
            return index;
        }



        private List<WCSCELL> CollectBrParkingCandidatesByBfs(
         WCSCELL startNode,
         Dictionary<long, WCSCELL> spatialIndex,
         HashSet<string> occupiedCells,
        string taskLaterLockedCells,
         string cannotGo,
         string cannotGoCharge,
         int maxSearchsteps,
         int maxCandidates
         )
        {
            var candidates = new List<WCSCELL>(Math.Min(maxCandidates, 16));
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { startNode.cell_code };
            var queue = new Queue<(WCSCELL cell, int steps)>();
            queue.Enqueue((startNode, 0));
            ReadOnlySpan<(int dx, int dy)> directions = [(0, -1), (0, 1), (-1, 0), (1, 0)];
            while (queue.Count > 0 && candidates.Count < maxCandidates)
            {
                var (current, steps) = queue.Dequeue();
                if (steps >= maxSearchsteps)
                {
                    continue;
                }
                if (IsBrParkingCandidate(current, startNode, occupiedCells, taskLaterLockedCells, cannotGo, cannotGoCharge))
                {
                    candidates.Add(current);
                }
                int nextSteps = steps + 1;
                foreach (var (dx, dy) in directions)
                {
                    if (!spatialIndex.TryGetValue(BrCellKey(current.f_z, current.f_x + dx, current.f_y + dy), out var neighbor))
                    {
                        continue;
                    }
                    if (!visited.Add(neighbor.cell_code))
                    {
                        continue;
                    }
                    if (!IsBrTraversableCell(neighbor, startNode, occupiedCells))
                    {
                        continue;
                    }
                    queue.Enqueue((neighbor, nextSteps));
                }

            }
            return candidates;
        }



        private static long BrCellKey(int z, int x, int y) => ((long)z << 32 | ((long)(x & 0xFFFF) << 16) | (long)(y & 0xFFFF));

        private bool IsBrParkingCandidate(
     WCSCELL cell,
     WCSCELL startNode,
     HashSet<string> occupiedCells,
     string taskLaterLockedCells,
     string cannotGo,
     string cannotGoCharge)
        {
            if (cell.cell_type != 1)
            {
                return false;
            }

            if (string.Equals(cell.cell_code, startNode.cell_code, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(taskLaterLockedCells) && taskLaterLockedCells.Contains(cell.cell_code))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(cannotGo) && cannotGo.Contains(cell.cell_code))
            {
                return false;
            }
            if (!string.IsNullOrEmpty(cannotGoCharge) && cannotGoCharge.Contains(cell.cell_code))
            {
                return false;
            }
            var sameGrop = com.GetGroupCell(cell);
            foreach (var gropCell in sameGrop)
            {
                if (gropCell == null)
                {
                    continue;
                }
                if (occupiedCells.Contains(gropCell.cell_code))
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsBrTraversableCell(WCSCELL cell, WCSCELL startNode, HashSet<string> occupiedCells)
        {
            if (cell.cell_type <= 0)
            {
                return false;

            }
            if (string.Equals(cell.cell_code, startNode.cell_code, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (occupiedCells.Contains(cell.cell_code))
            {
                return false;
            }
            if (cell.cell_type == 10 && cell.run_status_rms > 0)
            {
                return false;
            }
            return true;
        }
    }
}
