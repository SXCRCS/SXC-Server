using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收数据命令处理成功时，处理扫码申请
    /// </summary>
    [EventHandlerIndex(40)]
    public sealed class AutoReceiveFourEventHandler_Status(
        ILogger<AutoReceiveFourEventHandler_Status> logger, // 日志
        IRmsInstructionsRepository rmsInstructionsRepository,
        IRMSTaskRepository rMSTaskRepository,
        IInterfaceService interfaceService,          // 接口域共享服务
        CommonOption com
    ) : EventHandler<AutoReceiveFourEvent>
    {
        /// <summary>
        /// 更新任务为已发送状态
        /// </summary>
        public override async Task Handle(AutoReceiveFourEvent @event, CancellationToken cancellationToken)
        {
            if (@event.EventName == "Status"&& @event !=null)
            {


                var curTask = @event.instr.FirstOrDefault();
                //CheckOk（校验成功） 2  curTask.Cache_end_cell != null && curTask.Cache_locked_cell != null  && 
                //logger.LogInformation(1, "curTask.Cache_locked_cell"+ curTask.Cache_locked_cell+ "curTask.Cache_end_cell"+ curTask.Cache_end_cell+ "curTask.MoreThan20"+ curTask.MoreThan20);
                //if (!string.Equals(curTask.Cache_locked_cell,"-")&& !string.Equals(curTask.Cache_end_cell,"-") && curTask.MoreThan20 !=0)//!string.IsNullOrEmpty(curTask.Cache_locked_cell)&& !string.IsNullOrEmpty(curTask.Cache_end_cell)
                if (!string.Equals(curTask.Cache_locked_cell, "-") && (!string.Equals(curTask.Cache_end_cell, "-") || (string.Equals(curTask.Cache_end_cell, "-") && !string.Equals(curTask.Cache_end_cell_Last, "-"))) && curTask.MoreThan20 != 0 && curTask.MoreThan20 != curTask.MoreThan20Rec)
                {

                    //if ((@event.BufferCommandState == 2 && @event.CommandState == 3) || (@event.CommandState == 4 && @event.BufferCommandState == 2))
                    if (((@event.BufferCommandState == 2 && @event.CommandState == 3) || (@event.CommandState == 4 && @event.BufferCommandState == 2)) && curTask.MoreThan20 != curTask.MoreThan20Rec && @event.BufferCommandID == curTask.instructions_no_send)
                    {
                        string current_cell = @event.CurTotalH.cell_code;
                        //检验成功的更新小任务表     判断是不是直行加直行的任务   是的话
                        //await  Task.Delay(1000, cancellationToken);
                        var updateTask = await rmsInstructionsRepository.UpdateInstructionRunAndRun(curTask, @event.CommandID, @event.BufferCommandID, current_cell);
                        if (!updateTask)
                        {
                            await rmsInstructionsRepository.UpdateInstructionRunAndRun(curTask, @event.CommandID, @event.BufferCommandID, current_cell);
                            logger.LogInformation(1, "AutoReceive更新当前RMSINS直行+直行失败，设备号:" + @event.intDevice.ToString() + "****任务号:" + @event.CommandID.ToString() + "****大任务号:" + @event.TaskID);

                        }
                        //    .ContinueWith(t =>
                        //{
                        //    if (t.IsFaulted)
                        //    {
                        //        logger.LogInformation(1,"AutoReceive更新当前RMSINS直行+直行失败，设备号:" + @event.intDevice.ToString() + "****任务号:" + @event.CommandID.ToString() + "****大任务号:" + @event.TaskID);
                        //    }
                        //});
                        logger.LogInformation(1, "成功AutoReceive更新当前RMSINS直行+直行，设备号:" + @event.intDevice.ToString() + "****任务号:" + @event.CommandID.ToString() + "****大任务号:" + @event.TaskID);
                    }
                }
                else
                {
                    //if (@event.intOldCommandState != @event.CommandState)
                    //{
                    bool complete = false;
                    if (@event.CommandState == 4)
                    {

                        //大任务号
                        var rmsTaskChangeLayer = await rMSTaskRepository.GetRMSTaskNo(curTask.task_no);
                        //更新任务状态的完成时候 需要判断当前位置  是不是任务对应的位置  世仓特殊
                        if (rmsTaskChangeLayer == null)
                        {
                            return;
                        }




                        //string ChangeLayer = "02-04;02-27;30-15;30-04";
                        string ChangeLayer = com.GetDictValue("ChangeLayer");
                        string current_cell = @event.CurTotalH.cell_code;
                        if (ChangeLayer.Contains(@event.CurTotalH.cell_code.Substring(3)))
                        {
                            string startPrefix = curTask.end_cell.Substring(0, 2);
                            current_cell = $"{startPrefix:D2}-{@event.CurTotalH.cell_code.Substring(3)}";
                        }

                        //判断起点位置
                        //if (curTask.end_cell == @event.CurTotalH.cell_code)
                        if (curTask.end_cell == current_cell)
                        {
                            complete = true;
                        }

                        //取货
                        if (rmsTaskChangeLayer.status == 2)
                        {
                            if (@event.SplitByte_0 != 1)
                            {
                                complete = false;
                            }
                        }
                        //放货
                        if (rmsTaskChangeLayer.status == 4)
                        {
                            if (@event.SplitByte_0 == 1)
                            {
                                complete = false;
                            }
                        }
                        //充电 在充电
                        if (rmsTaskChangeLayer.status == 5)
                        {
                            if (@event.ChargeStatus == 0)
                            {
                                complete = false;
                            }
                        }

                        //充电结束 没在充电
                        if (rmsTaskChangeLayer.status == 6)
                        {
                            if (@event.ChargeStatus != 0)
                            {
                                complete = false;
                            }
                        }


                        if (complete)
                        {
                            //var update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);

                            //Update KUn 101.0: 完成态 status→999 死锁短重试，耗尽再抛给 CommandBus
                            //var update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);
                            //var update = false;
                            //for (int i = 0; i < 3; i++)
                            //{
                            //    try
                            //    {
                            //        update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);
                            //        break;
                            //    }
                            //    catch (SqlException ex) when (ex.Number == 1205 || ex.Number == 1213 || ex.Number == 60)
                            //    {
                            //        if (i == 2)
                            //        {
                            //            logger.LogInformation(1, "Update KUn 101.0 完成态更新任务状态死锁，状态:" + @event.CommandState + "任务号:" + @event.CommandID);
                            //            throw;
                            //        }
                            //        await Task.Delay(100 * (i + 1));
                            //    }
                            //}


                            //Update KUn 104.0: 同一 UoW 内死锁后事务已被 SQL 作废，禁止同事务短重试（否则易假成功再 Commit 报“事务已完成”）；直接抛给 CommandBus 整命令重试
                            //var update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);
                            var update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);










                            //string strNeedLockedClear = @event.instr.FirstOrDefault().locked_cell.ToString();
                            //string result = string.Join(";", strNeedLockedClear.Split(';', StringSplitOptions.RemoveEmptyEntries).TakeWhile(c => c != current_cell));
                            //logger.LogInformation(1, "任务完成部分解锁开始:" + result);
                            ////current_cell;
                            //if (update && !string.IsNullOrWhiteSpace(result)&& @event.instr.FirstOrDefault().device_command_index!=4)
                            //{
                            //    string[] lockCells = new HashSet<string>(result.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToArray();
                            //    for (int k = 0; k < lockCells.Length; k++)
                            //    {
                            //        string currentCell = lockCells[k];
                            //        var guidK = await cellCommonRepository.GetGuid(currentCell, @event.intDevice);
                            //        if (string.IsNullOrEmpty(guidK))
                            //        {
                            //            logger.LogInformation(1, "任务解锁失败,guid是null** 需要解锁货位:" + result);
                            //        }
                            //        var newGuid = guidS.GenerateGuidWithoutHyphens();
                            //        var re = await cellCommonRepository.UpdateRunStatusRms(0, @event.intDevice, currentCell, guidK, newGuid);
                            //        if (re)
                            //        {
                            //            logger.LogInformation(1, "任务完成部分解锁:" + currentCell);
                            //        }
                            //    }
                            //}

                            //if (!update)
                            //{
                            //    logger.LogInformation("AutoReceive更新当前RMSINS任务状态失败，设备号:" + @event.intDevice.ToString() + "****任务号:" + @event.CommandID.ToString() + "****大任务号:" + @event.TaskID);
                            //}



                            //    .ContinueWith(t =>
                            //{
                            //    if (t.IsFaulted)
                            //    {
                            //        logger.LogInformation("AutoReceive更新当前RMSINS任务状态失败，设备号:" + @event.intDevice.ToString() + "****任务号:" + @event.CommandID.ToString() + "****大任务号:" + @event.TaskID);
                            //    }
                            //});
                        }
                    }
                    else
                    {
                        if (@event.intOldCommandState != @event.CommandState)
                        {
                            //Update KUn 6.0 新增死锁重试
                            //for (int i = 0; i < 3; i++)
                            //{
                            //    try
                            //    {
                            //        var update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);
                            //    }
                            //    catch (SqlException ex) when (ex.Number == 1205)
                            //    {
                            //        if (i==2)
                            //        {
                            //            logger.LogInformation(1, "成功AutoReceive更新当前任务状态时候死锁了，状态:" + @event.CommandState+"任务号:"+ @event.CommandID);
                            //            return;
                            //        }
                            //        await Task.Delay(100 * (i + 1)); // 死锁重试
                            //    }

                            //}

                            //Update KUn 104.0: 同事务禁止死锁短重试，直接抛给 CommandBus
                            var update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);

                            //Update KUn 101.0: 非完成态死锁短重试，耗尽再抛（不再 return 吞掉）
                            //var update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);

                            //var update = false;
                            //for (int i = 0; i < 3; i++)
                            //{
                            //    try
                            //    {
                            //        update = await rmsInstructionsRepository.UpdateInstructionStatus(@event.CommandState, @event.CommandID);
                            //        break;
                            //    }
                            //    catch (SqlException ex) when (ex.Number == 1205 || ex.Number == 1213 || ex.Number == 60)
                            //    {
                            //        if (i == 2)
                            //        {
                            //            logger.LogInformation(1, "Update KUn 101.0 非完成态更新任务状态死锁，状态:" + @event.CommandState + "任务号:" + @event.CommandID);
                            //            throw;
                            //        }
                            //        await Task.Delay(100 * (i + 1));
                            //    }
                            //}
                            try
                            {
                                #region 给WMS更新第一回大任务状态
                                if (curTask.task_kind == 1 && curTask.status != 0 && @event.CommandState == 3 && curTask.status != 3 && curTask.status != 6 && curTask.send_time.HasValue && curTask.orderIndex == 1)
                                {
                                    var StartTime = await rMSTaskRepository.GetRMSTaskNo(curTask.task_no);
                                    logger.LogInformation(1, "给WMS更新当前任务时间 查询:" + curTask.task_no.ToString());
                                    if (StartTime != null)
                                    {
                                        if (!StartTime.start_time.HasValue)
                                        {
                                            await rMSTaskRepository.RmsTaskRunInstruction(curTask.task_no);
                                            if (StartTime.Relative_task_no > 0 && StartTime.status == 1 && StartTime.update_time.HasValue)
                                            {
                                                // 反馈任务状态
                                                await interfaceService.SyncOutput("WMS", "VehicleExecute", StartTime.Relative_task_no.ToString(), null, null);
                                                logger.LogInformation(1, "给WMS更新当前任务时间IOControl查询:" + StartTime.Relative_task_no.ToString());
                                            }
                                        }
                                    }
                                }


                                #endregion

                                //#region  给大任务更新故障
                                //await instructionRepository.UpdateState(instruction.Id, InstructionState.Error, $"{{\"device\":\"{@event.Device.Id}\",\"error\":{(@event.Error > 0 ? @event.Error : -1)}}}");
                                //#endregion

                            }
                            catch (Exception ex)
                            {

                                logger.LogInformation(1, "给WMS更新当前任务时间 异常,设备:" + @event.intDevice.ToString() + "****异常:" + ex);
                                throw new Exception("AutoReceiveFourEvent", ex);
                            }
                        }



                        //if (!update)
                        //{
                        //    logger.LogInformation("AutoReceive更新当前RMSINS任务状态失败，设备号:" + @event.intDevice.ToString() + "****任务号:" + @event.CommandID.ToString() + "****大任务号:" + @event.TaskID);
                        //}
                        //    .ContinueWith(t =>
                        //{
                        //    if (t.IsFaulted)
                        //    {
                        //        logger.LogInformation("AutoReceive更新当前RMSINS任务状态失败，设备号:" + @event.intDevice.ToString() + "****任务号:" + @event.CommandID.ToString() + "****大任务号:" + @event.TaskID);
                        //    }
                        //});
                    }
                    //}

                }
            }
        }
    }
}
