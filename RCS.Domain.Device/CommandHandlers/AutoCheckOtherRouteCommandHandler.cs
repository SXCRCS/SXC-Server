using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Device.Strategies;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    ///Update KUn 3.0
    ///拆分出的路径走不通的 重新计算
    /// </summary>
    public sealed class AutoCheckOtherRouteCommandHandler(
        ILogger<AutoCheckOtherRouteCommandHandler> logger,     // 日志
        IRmsvehiclesRepository rmsvehiclesRepository,
        IRmsInstructionsRepository rmsInstructionsRepository,
        IRMSTaskRepository irmstaskRepository,
        CommonOption com,
        ICellCommonRepository cellCommonRepository,
        AStar astart
    ) : CommandHandler<AutoCheckOtherRouteCommand>
    {

        /// <summary>
        /// 路径上有货变更
        /// Update KUn 2.0路径不通调用其他路径生辰路径的方法
        /// 排除 201 的就是走不了的  就不需要在拆了
        /// </summary>

        public override async Task Handle(AutoCheckOtherRouteCommand command, CancellationToken cancellationToken)
        {

            try
            {
                #region    途中有货的  910   发送任务里面判断增加的
                var allInstr = await rmsInstructionsRepository.SelectByInstructionsLevel(com.RouteHaveGood);
                if (allInstr == null || allInstr.Count() == 0)
                {
                    return;
                }
                #endregion


                List<PLogicAlgorithm.LockedPair> lockedRms = new();
                List<Rms_vehicles> allRms = await rmsvehiclesRepository.GetRMSVehicleList();
                if (allRms == null || allRms.Count == 0) return;


                foreach (var instr in allInstr)
                {
                    if (instr is null || instr.rms_no is 0)
                    {
                        return;
                    }
                   


                    //var rms = allRms.Where(a => a.rms_name == instr.rms_no.ToString()).FirstOrDefault();
                    //var rms = allRms .FirstOrDefault(a => int.TryParse(a.rms_name, out int num) && num == instr.rms_no);
                    var rmsDict = allRms.ToDictionary(a => int.Parse(a.rms_name));

                    var rms = rmsDict.TryGetValue(instr.rms_no, out var val) ? val : null;
                    if (rms != null)
                    {
                        //大任务号查询出当前的任务
                        var task = await irmstaskRepository.GetRMSTaskNo(instr.task_no);

                        //if (rms.current_cell.Substring(0, 2) == null)
                        //{
                        //    return;
                        //}

                        //int startLayer = Convert.ToInt32(rms.current_cell.Substring(0, 2));
                        //int startLayer = Convert.ToInt32(rms.current_cell[0..2]);


                        int startLayer = int.Parse(rms.current_cell.AsSpan(0, 2));

                        if (task.Error_SplitStatus == 201)
                        {
                            logger.LogInformation(1, "CheckOtherRoute***送货途中有货方法任务不能拆分");
                            return;
                        }

                        var startCellCode = rms.current_cell;
                        var endCellCode = task.End_Cell;

                        #region    终点位置校验 终点有货
                        //如果终点有货，则不能找到新的路径
                        var endCellHaveGoods = await cellCommonRepository.GetCellFromZXY(endCellCode);
                        if (endCellHaveGoods != null)
                        {
                            #region 
                            //if (endCellHaveGoods.cell_status != 0 && endCellHaveGoods.cell_type == 1)
                            //{
                            //    var updateremark = endCellCode + "终点位置有货，无法生成路径，请人工检查。";
                            //    if (!string.Equals(task.remark, updateremark))
                            //    {
                            //        task.remark = endCellCode + "终点位置有货，无法生成路径，请人工检查。";
                            //        if (task.task_level < com.RmsTaskSplitError)
                            //        {
                            //            //任务异常
                            //            task.task_level = com.RmsTaskSplitError;
                            //        }
                            //        await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                            //    }
                            //    continue;
                            //}
                            #endregion

                            //if (endCellHaveGoods.cell_status != 0 && endCellHaveGoods.cell_type == 1)
                            if (endCellHaveGoods is { cell_status: not 0, cell_type: 1 })
                            {
                                string remark = $"{endCellCode}终点位置有货，无法生成路径，请人工检查。";

                                if (string.Equals(task.remark, remark))
                                {
                                    continue;
                                }

                                task.remark = remark;

                                if (task.task_level < com.RmsTaskSplitError)
                                {
                                    task.task_level = com.RmsTaskSplitError;
                                }
                                await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                                continue;
                            }
                        }
                        #endregion

                        #region 调用A*算法

                        var startCell = com.GetCellFromZXY(startCellCode);
                        var endCell = com.GetCellFromZXY(endCellCode);

                        //if (startCell == null)
                        //{
                        //    task.remark = "小车当前坐标无法解析，无法生成移动路径。" + task.Start_cell;
                        //    if (task.task_level < com.RmsTaskSplitError)
                        //    {
                        //        //任务异常
                        //        task.task_level = com.RmsTaskSplitError;
                        //    }
                        //    await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                        //    continue;
                        //}

                        if (startCell is null)
                        {
                            const string errorMsg = "小车当前坐标无法解析，无法生成移动路径。";
                            string remark = $"{errorMsg}{task.Start_cell}";

                            if (task.remark == remark) continue;

                            task.remark = remark;

                            if (task.task_level < com.RmsTaskSplitError)
                            {
                                task.task_level = com.RmsTaskSplitError;
                            }

                            await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                            continue;
                        }


                        if (endCell is null)
                        {
                            var remark = $"目标货位无法解析，无法生成移动路径。{task.End_Cell}";
                            if (task.remark == remark) continue;

                            task.remark = remark;
                            if (task.task_level < com.RmsTaskSplitError)
                                task.task_level = com.RmsTaskSplitError;

                            await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                            continue;
                        }



                        //if (endCell == null)
                        //{
                        //    task.remark = "目标货位无法解析，无法生成移动路径。" + task.End_Cell;
                        //    if (task.task_level < com.RmsTaskSplitError)
                        //    {
                        //        //任务异常
                        //        task.task_level = com.RmsTaskSplitError;
                        //    }
                        //    await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                        //    continue;
                        //}

                        //写死的地图
                        //AStarAlgorithmMapp ms = new AStarAlgorithmMapp(27, 31);
                        //  ms = new AStarAlgorithmMapp(27, 31);


                        //这里从货位表中获取节点属性，必须过滤层，只获取当前层的节点
                        var allNode = await cellCommonRepository.GetAllCurCell(startLayer);
                        var emptyCar = false;
                        List<WCSCELL> noRmsCell = null;
                        await astart.MakeMappNodeState(allNode, startCellCode, endCellCode, emptyCar, noRmsCell, false,true, allInstr.FirstOrDefault().rms_no);
                        await astart.MakeMappNodeEdge(allNode, startCellCode, endCellCode, emptyCar);
                        //根据已经设置好的地图ms，生成AStarNode
                        astart.GeneralNodeListAndEdge();
                        Dictionary<string, int> locker = null;
                        var routeKeyNodes = astart.GetUsefulRouteNode(startCellCode, endCellCode, false, locker, out int allCount);
                        #endregion

                        if (routeKeyNodes == null)
                        {
                            //var UpdateRemark = "无法从四向车当前位置" + startCellCode + "到终点" + endCellCode + "，请检查起点和终点外侧是否有货阻挡";
                            //if (!string.Equals(UpdateRemark, task.remark))
                            //{
                            //    task.remark = UpdateRemark;
                            //    if (task.task_level < com.RmsTaskSplitError)
                            //    {
                            //        //任务异常
                            //        task.task_level = com.RmsTaskSplitError;
                            //    }
                            //    await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                            //}
                            //continue;

                            string remark = $"无法从四向车当前位置{startCellCode}到终点{endCellCode}，请检查起点和终点外侧是否有货阻挡";
                            if (task.remark == remark) continue;

                            task.remark = remark;
                            if (task.task_level < com.RmsTaskSplitError)
                                task.task_level = com.RmsTaskSplitError;

                            await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                            continue;
                        }
                        else
                        {
                            //有路径可以，则删除当前任务的所有指令，
                            var deleteCurInstr = await rmsInstructionsRepository.DeleteInstructionTask(instr.task_no);
                            string logMessage = $"{deleteCurInstr}***{instr.pallet_barcode}路径上有货，但可以重新计算路径。指令起点：{instr.start_cell}指令终点：{instr.end_cell}";
                            logger.LogInformation(1, "CheckOtherRoute***变更路径*****:" + logMessage);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogInformation(1, "CheckOtherRoute***送货途中有货方法异常:" + ex.Message);
                return;
            }
        }
    }
}
