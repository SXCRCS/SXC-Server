using AutoMapper;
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
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using static System.Collections.Specialized.BitVector32;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// Kevin 获取T_DEVICE_TASK 表中四向车的任务插入到 rms_tasks
    /// </summary>
    public sealed class AutoFinishRmsinstructionsCommandHandler(
        ILogger<AutoFinishRmsinstructionsCommandHandler> logger,     // 日志
        IRMSTaskRepository irmstaskRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        ICellCommonRepository cellCommonRepository,
        IRmsInstructionsRepository rmsInstructionsRepository,
        CommonOption com,
        IServiceProvider serviceProvider,              // 服务供应商
        AutoBettey bettey,
        IInterfaceService interfaceService,
        ISocketConnection socketConnection,  // 监控连接
        GuidS guidS,
        ICommandBus  commandBus
    ) : CommandHandler<AutoFinishRmsinstructionsCommand>
    {

        /// <summary>
        /// 处理程序   小任务完成拆分JOB
        /// </summary>
        //private static readonly SemaphoreSlim _globalLockcomplete = new SemaphoreSlim(1, 1);
        public override async Task Handle(AutoFinishRmsinstructionsCommand command, CancellationToken cancellationToken)
        {

            // 全局锁：覆盖所有指令处理逻辑
            //await _globalLockcomplete.WaitAsync(cancellationToken);
            try
            {

                // 取出小任务表中所有行  任务  -1的是隐藏任务不发送
                List<Rms_instructions> _rmsInstructions = await rmsInstructionsRepository.GetRMSInstructionscOMPLETEList();
                var rmsInstructions = _rmsInstructions.Where(a => a.status != -1 ).OrderBy(a => a.task_no).ThenByDescending(a => a.instructions_level).ThenBy(a => a.instructions_no).ToList();

                if (rmsInstructions.Count > 0)
                {
                    // 遍历指令
                    foreach (var instr in rmsInstructions)
                    {
                        #region  是否是 每个大任务号里最小的任务  WMS控制货位的顺序 
                        ////先按照大任务号排序 在按照小任务号排序
                        //var min = rmsInstructions.Where(a => a.task_no == instr.task_no && a.instructions_no < instr.instructions_no && a.status != -1).FirstOrDefault();
                        //if (min != null)
                        //{
                        //    continue;
                        //}
                        #endregion
                        logger.LogInformation(1, "当前发送的小任务完成****" + instr.instructions_no_send.ToString());
                        switch (instr.status)
                        {
                            case 999://完成  Kevin
                                await DealInstrWithStatus_Finish(instr, command, cancellationToken);
                                break;

                            default:
                                break;
                        }

                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogInformation(1, "AutoFinishRmsinstructionsCommandHandler****异常" + ex.Message);
                await commandBus.Notify("AutoFinishRmsTaskCommandHandler", ex.Message);
            }
            finally
            {
                //_globalLockcomplete.Release(); // 确保锁释放
            }




        }





        /// <summary>
        /// 处理指令为999的数据
        /// Kevin
        /// </summary>
        /// <param name="instr"></param>
        /// 

        //private readonly SemaphoreSlim _Finish = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<string,SemaphoreSlim> _taskSemaphores = new ConcurrentDictionary<string, SemaphoreSlim>();
        private readonly int _semMaxConcurrency = 1;//同一个任务只允许1个并发

        public async Task<bool> DealInstrWithStatus_Finish(Rms_instructions instr, AutoFinishRmsinstructionsCommand command, CancellationToken cancellationToken)
        {
            var instructionNoLocked = instr.instructions_no.ToString();
            var _Finish = _taskSemaphores.GetOrAdd(instructionNoLocked,k=> new SemaphoreSlim(_semMaxConcurrency,_semMaxConcurrency));
            bool acquired =  await _Finish.WaitAsync(0,cancellationToken);
            if (!acquired)
            {
                logger.LogInformation(1,$"任务号{instructionNoLocked}正在处理，跳出本次完成直接返回");
                return false;
            }
            bool result = false;
            try
            {
                //#region  1.1 校验当前步骤是不是相等 控制多线程 ook
                //var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
                //if (curRmstask.status != 1)
                //{
                //    return;
                //}
                //#endregion
                #region 新增时间控制 Update KUn 4.0 
                if (instr.LastHandleTime is { } && (DateTime.Now - DateTime.Parse(instr.LastHandleTime)).TotalMilliseconds < 800)
                {
                    return result;
                }
                instr.LastHandleTime = DateTime.Now.ToString();
                await rmsInstructionsRepository.updateInslastTime(instr);
                #endregion


                //通过大任务号取出大任务
                var task = await irmstaskRepository.GetRmsTaskByTaskNo(instr.task_no);
                if (task ==null)
                {
                    return false;
                }
                //通过车号取出当前车的信息
                var rms = await rmsvehiclesRepository.GetRmsVehicle(instr.rms_no);

                if (task != null)
                {
                    var next = await com.GetNextInstr(instr, serviceProvider);
                    //充电和避让任务 到达终点了对应的大任务就完成
                    //但是换层任务有 换层任务任务类型让管理写5


                    //换层  避让  充电任务的完成
                    if (instr.CommandType >= 5 || task.task_kind == 100)
                    {
                        #region 没有下一条小任务 当前任务直接完成
                        //判断有没有下一条任务  没下一条任务直接给大任务完成
                        if (next == null)
                        {
                            //换层都是5
                            if (instr.CommandType == 5)
                            {
                                //string strAllCharingStation = "01-01-27;02-01-27;03-01-27;04-01-27";
                                string strAllCharingStation = com.GetDictValue("AllChargingPositions");
                                if (instr.start_cell.Contains(strAllCharingStation))
                                {
                                    //是去充电位的任务  生成充电指令
                                    //结束当前车充电任务  
                                    string SeDevice = $"{180}{Convert.ToInt32(instr.end_cell.Substring(0, 2))}";
                                    var bean = new RMSTasks
                                    {
                                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                                        Relative_task_no = -1,
                                        Start_Device = Convert.ToInt32(SeDevice),
                                        End_Device = Convert.ToInt32(SeDevice),
                                        Start_cell = instr.end_cell,
                                        Current_Cell = "0",
                                        End_Cell = instr.end_cell,
                                        Rms_Id = instr.rms_no,
                                        Rms_no = instr.rms_no,
                                        pallet_barcode = instr.pallet_barcode,
                                        status = 4,
                                        origin_pallet_barcode = "-",
                                        deal_flag = 0,
                                        task_level = 0,
                                        remark = "充电开始",
                                        task_kind = 99,
                                        br_back = 0,
                                        create_time = DateTime.Now,
                                        Start_Z = Convert.ToInt32(instr.end_cell.Substring(0, 2)),
                                        End_Z = Convert.ToInt32(instr.end_cell.Substring(0, 2)),
                                        Error_SplitStatus = 0
                                    };
                                    await bettey.CreateBetteyTaskAsync(bean);
                                }
                            }
                            //是充电任务 去充电位的类型 99 生成充电任务97
                            if (instr.CommandType == 99)
                            {
                                //是去充电位的任务  生成充电指令
                                //结束当前车充电任务  
                                string SeDevice = $"{180}{Convert.ToInt32(instr.end_cell.Substring(0, 2))}";
                                var bean = new RMSTasks
                                {
                                    Task_no = await com.GetRmsTaskNo(serviceProvider),
                                    Relative_task_no = -1,
                                    Start_Device = Convert.ToInt32(SeDevice),
                                    End_Device = Convert.ToInt32(SeDevice),
                                    Start_cell = instr.end_cell,
                                    Current_Cell = "0",
                                    End_Cell = instr.end_cell,
                                    Rms_Id = instr.rms_no,
                                    Rms_no = instr.rms_no,
                                    pallet_barcode = instr.pallet_barcode,
                                    status = 4,
                                    origin_pallet_barcode = "-",
                                    deal_flag = 0,
                                    task_level = 0,
                                    remark = "充电开始",
                                    task_kind = 97,
                                    br_back = 0,
                                    create_time = DateTime.Now,
                                    Start_Z = Convert.ToInt32(instr.end_cell.Substring(0, 2)),
                                    End_Z = Convert.ToInt32(instr.end_cell.Substring(0, 2)),
                                    Error_SplitStatus = 0
                                };
                                await bettey.CreateBetteyTaskAsync(bean);
                            }


                            task.status = 999;
                            await irmstaskRepository.updateRmsStatus(task);
                            //最后一段清除货位锁
                            await cellCommonRepository.UpdateRunStatusRms(instr.rms_no);
                            logger.LogInformation(1, "DealInstrWithStatus_Finish****避让和充电小任务完成****没有下一段清除锁****"+ instr.rms_no.ToString());
                        }
                        #endregion

                        #region  充电结束，把四向车任务任务标记为完成
                        //if (instr.device_command_index == 6) //instr.device_command_index == 4 ||
                        //{
                        //    task.status = 999;
                        //    await irmstaskRepository.updateRmsStatus(task);
                        //}
                        #endregion
                    }
                    else
                    {
                        if (next == null)
                        {
                            #region 四向车到达起点  下一步取货动作   
                            //小车导航去起点完成时候  把任务状态变成下一步，取货动作
                            if (task.status == 1 && task.Start_cell == instr.end_cell && task.Start_cell == rms.current_cell && instr.device_command_index != 3)
                            {
                                //小车取货
                                //将任务状态修改为2
                                task.status = 2;
                                await irmstaskRepository.updateRmsStatus(task);
                            }
                            #endregion

                            #region  四向车去起点取货完成后 取货动作命令字是3
                            if (task.status == 2 && task.Start_cell == instr.end_cell && task.Start_cell == rms.current_cell && instr.device_command_index == 3)
                            {
                                //小车取货
                                //将任务状态修改为2
                                task.status = 3;
                                await irmstaskRepository.updateRmsStatus(task);
                                //当前大任务是存在的  不是避让和充电任务
                                if (task != null && (task.task_kind != 100 && task.task_kind != 99))
                                {
                                    //取出大任务起点货位的所有信息
                                    var startCell = await cellCommonRepository.GetCellFromZXY(task.Start_cell);

                                    if (startCell != null)// && (string.IsNullOrEmpty(startCell.cell_code_wms) || startCell.cell_code_wms == "0")
                                    {
                                        if (startCell.cell_type == 10 && startCell.double_fork == 1 && instr.CommandType != 1 && !string.IsNullOrEmpty(startCell.cell_code_wms))
                                        {
                                            //母轨不用更改货位状态    站体逻辑有货
                                            var logicStock = await cellCommonRepository.SelectCellByCellWMS(startCell.cell_code_wms);

                                            if (logicStock != null && logicStock.cell_code != null)
                                            {
                                                await cellCommonRepository.UpdateCellIsDelete(logicStock.cell_code, false);
                                            }
                                        }
                                        else
                                        {
                                            startCell.cell_status = 0;   //起点无货
                                            startCell.run_status = 0;    //取消wcs锁定
                                            await cellCommonRepository.UpdateCellStatusandRunStatus(startCell.cell_code, "0", "0");

                                            if (!string.IsNullOrEmpty(startCell.cell_code))
                                            {

                                                await socketConnection.Broadcast(startCell.cell_code, new JObject() { ["loaded"]=0, ["state"] = "offline" });
                                            }
                                           

                                            logger.LogInformation(1, "DealInstrWithStatus_Finish****取货任务完成时,小任务号：" + instr.instructions_no + "货位****" + startCell.cell_code + "****变更为无货");
                                        }
                                    }
                                    //wCSTaskRepository.updateWMSFlag
                                    //_wcstaskRep.CopyNew().AsUpdateable().SetColumns(a => a.Status == 2).Where(a => a.PalletBarcode == instr.PalletBarcode).ExecuteCommand();

                                }
                            }
                            #endregion

                            #region 四向车去终点送后 运动指令完成
                            if (task.status == 3 && task.End_Cell == instr.end_cell && task.End_Cell == rms.current_cell && instr.device_command_index != 3)
                            {

                                //将任务状态修改为4 放货
                                task.status = 4;
                                await irmstaskRepository.updateRmsStatus(task);
                            }


                            #endregion
                        }
                    }

                    #region 取货完成时候 判断取货层间线对应的提升机 对应提升机 cellCode 的锁是不是当前车 是 就更新下一条小任务的锁 加个提升机
                    //新增修改  入库或者移库任务的取货完成  都要清除去起点的多多锁定的点
                    var intStation = com.GetDictValue("入库层间线");
                    if (instr.device_command_index == 2 && instr.CommandType ==1 && intStation.Contains(rms.current_cell))
                    {

                        logger.LogInformation(2, "层间线取货完成,当前车位置：" + rms.current_cell+"托盘条码:" + instr.pallet_barcode+"****大任务号****"+ instr.task_no+"****车号****"+instr.rms_no);

                        var vehicleCell =rms.current_cell;
                        //查出当前车锁定的位置  应该只有自己和提升机  或者多锁定的点
                        var lockedCell =  await  cellCommonRepository.SelectCellLockedExceptSelf(rms.rms_id);
                        foreach (var itemlockedCell in lockedCell)
                        {
                            if (string.Equals(itemlockedCell.cell_code, vehicleCell))
                            {
                                continue;
                            }
                            if (itemlockedCell.cell_type == 10 && itemlockedCell.double_fork == 1)
                            {
                                var inLiftNumber = com.GetDictValue("入库提升机编号");
                                if (inLiftNumber.Contains(itemlockedCell.cell_code_wms))
                                {
                                    int intVehicle = rms.rms_id;
                                    var guidK = await cellCommonRepository.GetGuid(itemlockedCell.cell_code, intVehicle);
                                    var newLocked = itemlockedCell.cell_code;
                                    if (string.IsNullOrEmpty(guidK))
                                    {
                                        logger.LogInformation(1, "完成解锁失败，guid是null**需要解锁的货位:" + newLocked);
                                        break;
                                    }
                                    var newGuid = guidS.GenerateGuidWithoutHyphens();
                                    var re = await cellCommonRepository.UpdateRunStatusRms(0, intVehicle, newLocked, guidK, newGuid);
                                    logger.LogInformation(1, "四向车取层间线任务完成时候解锁自己锁定的提升机,替换原来锁" + newLocked + "处理返回值" + re);
                                    break;
                                }
                            }
                        }
                    }

                    #endregion

                    #region 送货完成时，把大任务标记为送货完成（同时更新终点货位的状态和锁定状态）   更新终点位置有货的  推给前端
                    if (instr.device_command_index == 4)
                    {
                        if (task != null && (task.task_kind != 100 && task.task_kind != 99))
                        {

                            var endCell = await cellCommonRepository.GetCellFromZXY(instr.end_cell);


                            if (endCell != null)//&& (!string.IsNullOrEmpty(endCell.cell_code_wms) || endCell.cell_code_wms == "0")
                            {
                                //出库站台加逻辑有货
                                if (endCell.cell_type == 10 && endCell.double_fork == 1 && (instr.CommandType == 2 || instr.CommandType == 3) && !string.IsNullOrEmpty(endCell.cell_code_wms))
                                {
                                    //母轨不用更改货位状态  用来做逻辑有货
                                    await cellCommonRepository.UpdateCellIsDelete(endCell.cell_code, true);
                                }
                                else
                                {
                                    endCell.cell_status = 1; //终点有货
                                    //endCell.run_status = 0;  //取消wcs锁定

                                    //run_status_rms 变成0  cell_status 变成1 有货
                                    await cellCommonRepository.UpdateCellStatusandRunStatus(endCell.cell_code, "1", "0");
                                    string ControllerName = instr.pallet_barcode;
                                    logger.LogInformation(1, "DealInstrWithStatus_Finish****放货完成更新货位有货库存,任务号:" + instr.task_no.ToString()+ "******条码***" + ControllerName);


                                    if (!string.IsNullOrEmpty(endCell.cell_code))
                                    {

                                        await socketConnection.Broadcast(endCell.cell_code, new JObject() { ["loaded"] = 1, ["state"] = "offline" });
                                    }


                                    //放货完成更新条码
                                    await cellCommonRepository.UpdateBarcode(endCell.cell_code, ControllerName);
                                }
                            }
                            //大任务标记完成
                            task.status = 999;
                            await irmstaskRepository.updateRmsStatus(task);
                            //   _wcstaskRep.CopyNew().AsUpdateable().SetColumns(a => a.Status == 3).Where(a => a.Status > 0 && a.Status < 3 && a.PalletBarcode == instr.PalletBarcode).ExecuteCommand();
                        }
                    }
                    #endregion

                    #region 指令完成时，将所有的run_status_rms 锁定的货位释放,即lockedcell   这不能完成 程序清除完成时序靠后  不是等上一条完事在发下一条
                    if ( instr.device_command_index == 4)//instr.locked_cell != null && instr.locked_cell.Length > 0 &&
                    {
                        await cellCommonRepository.UpdateRunStatusRms(instr.rms_no);
                        logger.LogInformation(2, "DealInstrWithStatus_Finish****正常任务完成小任务完成****没有下一段清除锁****" + instr.rms_no.ToString()+"***任务号***"+instr.instructions_no+"****发送任务号***"+instr.instructions_no_send);

                        if (task.Relative_task_no >0)
                        {
                            // 反馈任务状态
                            await interfaceService.SyncOutput("WMS", "VehicleComplete", task.Relative_task_no.ToString(), null, null);
                        }
                       

                    }
                    #endregion

                }



                await rmsInstructionsRepository.DeleteInstructionTaskByInstructionNo(instr.instructions_no);
                result = true;

                //历史表 没写 后面补充把
                //await _rmsInstructionsHisRep.CopyNew().InsertAsync(new RMSInstructionsHis()
                //{
                //    InstructionsId = instr.InstructionsId,
                //    TenantId = instr.TenantId,
                //    TaskNo = instr.TaskNo,
                //    InstructionsNo = instr.InstructionsNo,
                //    TaskKind = instr.TaskKind,
                //    InstructionsLevel = instr.InstructionsLevel,
                //    RmsNo = instr.RmsNo,
                //    DeviceCommandIndex = instr.DeviceCommandIndex,
                //    Status = instr.Status,
                //    StartCell = instr.StartCell,
                //    EndCell = instr.EndCell,
                //    CurrentCell = instr.CurrentCell,
                //    LockedCell = instr.LockedCell,
                //    PalletBarcode = instr.PalletBarcode,
                //    SendCount = instr.SendCount,
                //    Remark = instr.Remark,
                //    CreateTime = instr.CreateTime,
                //    SendTime = instr.SendTime,
                //    UpdateTime = DateTime.Now,
                //    CreateUserId = instr.CreateUserId,
                //    UpdateUserId = instr.UpdateUserId,
                //    IsDelete = instr.IsDelete
                //});
            }
            catch (Exception ex)
            {
                logger.LogInformation(1, "四向车小任务完成时候异常" + ex.Message);
                throw new Exception("DealInstrWithStatus_Finish", ex);
            }
            finally
            {
                _Finish.Release();
                if (_Finish.CurrentCount ==1)
                {
                    _taskSemaphores.TryRemove(instructionNoLocked,out _);
                }
            }
            return result;

        }



    }
}
