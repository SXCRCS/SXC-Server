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
using static Org.BouncyCastle.Math.EC.ECCurve;
using static System.Collections.Specialized.BitVector32;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// Kevin RMS大任务完成
    /// </summary>
    public sealed class AutoFinishRmsTaskCommandHandler(
        ILogger<AutoFinishRmsTaskCommandHandler> logger,     // 日志
        IRMSTaskRepository irmstaskRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        IRmsInstructionsRepository rmsInstructionsRepository,
        CommonOption com,
        BiRang biRang,
        IInstructionRepository instructionRepository,
        IDeviceRepository deviceRepository,
        IInterfaceService interfaceService,
        IServiceProvider serviceProvider,
        ICommandBus commandBus
    ) : CommandHandler<AutoFinishRmsTaskCommand>
    {

        /// <summary>
        /// 处理程序   大任务完成拆分JOB
        /// </summary>
        /// 
        private static readonly SemaphoreSlim _globalTaskLockFinsh = new SemaphoreSlim(1, 1);
        //private static readonly SemaphoreSlim _globalTaskLock1 = new SemaphoreSlim(1, 1);

        public override async Task Handle(AutoFinishRmsTaskCommand command, CancellationToken cancellationToken)
        {
            await _globalTaskLockFinsh.WaitAsync(cancellationToken);
            try
            {
                //List<RMSTasks> allRmsTask = (await irmstaskRepository.GetDevicesList()).Where(a => a.status == 999).ToList();
                List<RMSTasks> allRmsTask = await irmstaskRepository.GetDevicesCompleteList();
                var completeTaskList = allRmsTask.OrderBy(a => a.Task_no).ThenBy(a => a.create_time);
                if (completeTaskList?.Any() == true)
                {
                    foreach (var task in completeTaskList)
                    {
                        //入参 是当前行
                        await DealOneTaskStatus(task, command, cancellationToken);
                    }
                }
                lock (allRmsTask)
                {
                    allRmsTask.RemoveAll(a => completeTaskList.Contains(a));
                }
            }
            catch (Exception ex)
            {
                logger.LogInformation(1, "AutoFinishRmsTaskCommandHandler****大任务自动完成异常:" + ex.Message );
                await commandBus.Notify("AutoFinishRmsTaskCommandHandler", ex.Message);
            }
            finally
            {
                _globalTaskLockFinsh.Release();
            }



        }

        /// <summary>
        /// 处理四向车的大任务，对应任务状态不同的状态标识，处理对应的逻辑
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> DealOneTaskStatus(RMSTasks task, AutoFinishRmsTaskCommand command, CancellationToken cancellationToken)
        {
            // 对单个任务的处理加锁（可选，根据实际并发强度调整）
            //await _globalTaskLock1.WaitAsync();
            logger.LogInformation(1, "DealOneTaskStatus****处理任务完成方法****" + task.ToString());
            //用任务状态进行步进判断
            //任务状态  任务没执行一步 对应的status 都会更新为新的状态
            switch (task.status)
            {
                case 999:
                    // 任务完成
                    await DealTaskWithStatus_Finish(task, command, cancellationToken);
                    break;
                default:
                    break;
            }
            return true;
        }


        /// <summary>
        /// Update KUn 6.0 内存锁
        /// </summary>
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _taskLocks = new();
        /// <summary>
        /// 任务完成 999
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_Finish(RMSTasks task, AutoFinishRmsTaskCommand command, CancellationToken cancellationToken)
        {
            var taskNo = task.Task_no.ToString();
            var sem = _taskLocks.GetOrAdd(taskNo,_=>new SemaphoreSlim(1,1));
            bool lockAcquired = false;

            try
            {
                lockAcquired = await sem.WaitAsync(0, cancellationToken);
                if (!lockAcquired)
                {
                    logger.LogInformation(1, $"任务并发拦截-任务{taskNo}正在处理或等待超时，本次跳过");
                    return;
                }

                #region 1.1 校验当前步骤是不是相等
                var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
                if (curRmstask==null || curRmstask.status != 999)
                {
                    return;
                }
                #endregion


                //true  是现场自动跑车的
                if (false)
                {
                    //查询出当前大任务的起点 Start_cell   截取出 Y  Y区间 是 21 到 30   取出Y  层z 默认手写 写死
                    //y 值到30 自动跳到x+1    拼接出新的 z-x-y  把当前点位更新给Start_cell，status 更新为1
                    //测试跑车用的 
                    #region
                    //if (task.status == 999&&task.Rms_Id==1023)
                    //{
                    //    var z = 1;
                    //    var x = Convert.ToInt32(task.Start_cell.Substring(3,2));
                    //    if (x == 35)
                    //    { 
                    //      return ;
                    //    }
                    //    var y = Convert.ToInt32(task.Start_cell.Substring(6, 2));
                    //    if (y >=30)
                    //    {
                    //        y = 21;
                    //        x += 1;

                    //    }
                    //    else
                    //    {
                    //        y += 1;

                    //    }

                    //    //if (x==14&& y== 30)
                    //    //{
                    //    //    x += 1;
                    //    //}

                    //    string strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    //    var c = com.GetCellFromZXY(strCurrentCell);
                    //    if (c != null)
                    //    {
                    //        await irmstaskRepository.updateRmsStatusAndStartTesting(task, strCurrentCell,1);
                    //    }
                    //    else
                    //    {

                    //        y += 1;
                    //        strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    //        await irmstaskRepository.updateRmsStartTesting(task, strCurrentCell); 
                    //    }
                    //}

                    //if (task.status == 999 && task.Rms_Id == 1026)
                    //{
                    //    var z = 3;
                    //    var x = Convert.ToInt32(task.Start_cell.Substring(3, 2));
                    //    if (x == 16)
                    //    {
                    //        return;
                    //    }
                    //    var y = Convert.ToInt32(task.Start_cell.Substring(6, 2));
                    //    if (y >= 18)
                    //    {
                    //        y = 1;
                    //        x += 1;

                    //    }
                    //    else
                    //    {
                    //        y += 1;

                    //    }

                    //    //if (x==14&& y== 30)
                    //    //{
                    //    //    x += 1;
                    //    //}

                    //    string strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    //    if ("14-01,25-18,16-18".Contains($"{x:D2}-{y:D2}"))
                    //    {
                    //        y += 1;
                    //    }
                    //    strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    //    var c = com.GetCellFromZXY(strCurrentCell);
                    //    if (c != null)
                    //    {
                    //        await irmstaskRepository.updateRmsStatusAndStartTesting(task, strCurrentCell, 1);
                    //    }
                    //    else
                    //    {
                    //        y += 1;
                    //        strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    //        await irmstaskRepository.updateRmsStartTesting(task, strCurrentCell);
                    //    }
                    //}

                    //if (task.status == 999 && task.Rms_Id == 1025)
                    //{
                    //    var z = 1;
                    //    var x = Convert.ToInt32(task.Start_cell.Substring(3, 2));
                    //    if (x == 28)
                    //    {
                    //        return;
                    //    }
                    //    var y = Convert.ToInt32(task.Start_cell.Substring(6, 2));
                    //    if (y >= 17)
                    //    {
                    //        y = 1;
                    //        x += 1;

                    //    }
                    //    else
                    //    {
                    //        y += 1;

                    //    }



                    //    string strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    //    if ("14-01,25-18".Contains($"{x:D2}-{y:D2}"))
                    //    {
                    //        y += 1;
                    //    }
                    //    strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    //    var c = com.GetCellFromZXY(strCurrentCell);
                    //    if (c != null)
                    //    {
                    //        await irmstaskRepository.updateRmsStatusAndStartTesting(task, strCurrentCell, 1);
                    //    }
                    //    else
                    //    {
                    //        y += 1;
                    //        strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    //        await irmstaskRepository.updateRmsStartTesting(task, strCurrentCell);
                    //    }
                    //}
                    #endregion

                    if (task.status != 999) return;

                    // 配置说明：
                    // 元组参数含义：(z值, x边界值, y边界值, 需要跳过的点位集合)
                    // - z值: 所在的层数
                    // - x边界值: X坐标达到此值时停止移动
                    // - y边界值: Y坐标达到此值时换行(重置为1，X+1)
                    // - 跳过点位集合: 遇到这些点位时自动Y+1跳过
                    var config = task.Rms_Id switch
                    {
                        // RMS 1026 配置
                        // z=3层, x最大16, y最大18
                        // 跳过点位: 14-01, 25-18, 16-18
                        10211 => (2, 36, 30, new HashSet<string> { "14-30", "16-21", "25-21", "35-21" }),
                        10251 => (3, 36, 31, new HashSet<string> { "14-30", "16-21", "25-21", "35-21", "32-31", "33-31", "34-31", "35-31" }),
                        _ => (0, 0, 0, null)
                    };



                    if (config.Item1 == 0) return;

                    var (z, xLimit, yLimit, excludeSet) = config;

                    var x = int.Parse(task.Start_cell.AsSpan(3, 2));
                    if (x == xLimit) return;

                    var y = int.Parse(task.Start_cell.AsSpan(6, 2));
                    (y, x) = y >= yLimit ? (1, x + 1) : (y + 1, x);

                    if (y >= yLimit)
                    {
                        x += 1;
                        y = 21;
                    }


                    var xy = $"{x:D2}-{y:D2}";
                    if (excludeSet?.Contains(xy) == true) y++;



                    var strCurrentCell = $"{z:D2}-{x:D2}-{y:D2}";
                    var cell = com.GetCellFromZXY(strCurrentCell);

                    if (cell != null)
                    {


                        await irmstaskRepository.updateRmsStatusAndStartTesting(task, strCurrentCell, 1);
                    }
                    else
                    {
                        y++;
                        await irmstaskRepository.updateRmsStartTesting(task, $"{z:D2}-{x:D2}-{y:D2}");
                    }








                }
                else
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

                        if (group != null && curVehical != null)
                        {
                            //换层任务
                            if (task.task_kind == 5)
                            {
                                if (group.Any(i => i.Index > curVehical.Index))
                                {
                                    logger.LogInformation(1, $"提升机换层给电气写5");
                                    var next = group.First(i => i.Index == curVehical.Index + 1 && i.Type == InstructionType.ElevatorSend);
                                    logger.LogInformation(1, $"提升机换层给电气写5开始{next.OriginalDevice.ToString()}");
                                    var device = await deviceRepository.GetDevice(next.OriginalDevice.ToString());
                                    var connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection;
                                    //Update KUn  4.0 入车完成   
                                    var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                                                   .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(device, null, InstructionHeader.Flag5))
                                                   .ContinueWith(t => t.Exception, cancellationToken);
                                    logger.LogInformation(1, $"提升机换层给电气写应答成功5{device.Id}***{exception}");
                                    if (exception != null)
                                    {
                                        await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception.InnerException,
                                            cancellationToken: cancellationToken);
                                        return;
                                    }
                                }
                            }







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

                        //更新IO_cONTROl  REMARK  车号？？？？？？  安迈接口的 傻逼要任务完成时候哪台车干活
                        await interfaceService.SyncOutput("WCS", "UpdateVehicle", task.Rms_Id.ToString(), task.Relative_task_no.ToString(), null);

                        //需要加一个当前任务如果是入库任务，车完成时候   判断下IO_Control 的终点，终点不一样记录日志
                        //更新新的终点给安迈？？？ 防止串盘？？？




                    }
                    #endregion

                    //任务完成插入历史记录
                    //  var returnRes = await rMSTaskHisRepository.InsertRmsTask(task);

                    #region 任务完成时，判断是否属于不能停车的位置   只有大任务是放货完成才能走

                    //终点 起点站台都设置成不能停车   还有特殊的一些点位？？？？
                    var notStop = com.GetDictValue("不能停车");

                    //终点是出库站台的需要进行避让任务 
                    if (string.IsNullOrEmpty(notStop) == false && notStop.Contains(task.End_Cell) == true && task.task_kind < 5)//&& task.status == 4
                    {

                        //查出车表中当前车的信息
                        var rms = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(task.Rms_no));

                        if (rms != null && task.End_Cell == rms.current_cell)
                        {
                            //任务完成，且车坐标与终点坐标一致， 同步方法
                            var re = await biRang.IdleRmsEvasionTask(task, task.Rms_no.ToString());

                            //if (re == true)
                            //{
                            //    //生成避让任务  正常需要增加个历史避让任务表 或者 日志去记录这件事情   待补充
                            //}
                            //else
                            //{
                            //    //如果存在不能避让的点  空车不能避让  加个日志吧      目前看不存在不能避让点    逻辑待补充
                            //}
                        }
                    }
                    #endregion
                }
            }
            catch (Exception ex)
            {
                
                logger.LogInformation("DealTaskWithStatus_Finish****异常****" + ex.Message);
                throw new Exception("DealTaskWithStatus_Finish", ex);
            }
            finally
            {
                //安全释放锁
                if (lockAcquired)
                {
                    sem.Release();
                    if (sem.CurrentCount ==1)
                    {
                        _taskLocks.TryRemove(taskNo, out _);
                      
                    }

                }
            
            
            }

        }




    }
}
