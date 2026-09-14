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
    public sealed class RmsUpToGetGoodsCommandHandler(
        ICommandBus commandBus,
        IRMSTaskRepository irmstaskRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        PLogicAlgorithm pLogicAlgorithm,
        ILogger<RmsUpToGetGoodsCommandHandler> _logger,
        IRmsInstructionsRepository rmsInstructionsRepository,
        CommonOption com
    ) : CommandHandler<RmsUpToGetGoodsCommand>
    {


        //全局锁
        private static readonly SemaphoreSlim _globalTaskLock = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim _globalTaskLock1 = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim _globalTaskLock2 = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 任务相关 四向车任务开始
        /// </summary>
        public override async Task Handle(RmsUpToGetGoodsCommand command, CancellationToken cancellationToken)
        {
            // 加锁：确保任务处理的原子性
            await _globalTaskLock.WaitAsync(cancellationToken);
            //需要设计个携带规则 
            //1.如果是入库任务  强制限制 先找个出库任务先干 找不到在干入库

            try
            {
                

                #region 找出RMS任务列表中的所有的大任务
                //找出所有RMS对应的大任务  不区分任务状态的
                List<RMSTasks> allRmsTask = await irmstaskRepository.GetUpAndDownRMSList();
                List<RMSTasks> needToRemove = new();
                #endregion

                #region 取货送货
                //先处理避让任务和充电任务  避让和充电任务的任务类型是 100 和 99  按照时间 顺序排序 create_time 是创建任务的时间 99  97是充电开始  98 是充电结束
                var UpandDownTaskList = allRmsTask.OrderBy(a=>a.task_kind).ThenBy(a => a.create_time).ThenBy(a=>a.status).ThenBy(a=>a.Task_no).ThenBy(a=>a.task_level);
                //判断取出的集合中是否有对应的避让或者充电任务
                if (UpandDownTaskList.Any() == true)
                {
                    foreach (var task in UpandDownTaskList)
                    {
                        //入参 是当前行
                        await DealOneTaskStatusUPandDown(task, command, cancellationToken);
                    }
                }

                //lock (allRmsTask)
                //{
                //    allRmsTask.RemoveAll(a => UpandDownTaskList.Contains(a));
                //}

                #endregion



            }
            catch (Exception ex )
            {
                _logger.LogInformation(1, "RmsUpToGetGoodsCommandHandler方法异常****:" + ex.Message);
                await commandBus.Notify("RmsUpToGetGoodsCommandHandler", ex.Message);
            }
            finally
            {
                _globalTaskLock.Release();
            }

        }


        /// <summary>
        /// 处理四向车的大任务，对应任务状态不同的状态标识，处理对应的逻辑
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public async Task<bool> DealOneTaskStatusUPandDown(RMSTasks task, RmsUpToGetGoodsCommand command, CancellationToken cancellationToken)
        {
            // 对单个任务的处理加锁（可选，根据实际并发强度调整）
            //await _globalTaskLock1.WaitAsync();
           
                //_logger.LogInformation(1, "DealOneTaskStatusDealone****方法任务****" + task.Task_no.ToString());
                _logger.LogInformation(1, "DealOneTaskStatusDealone****方法任务****" + task.Task_no.ToString());
                switch (task.status)
                {
                    case 2:
                        //取货
                        await DealTaskWithStatus_UpToGetGoods(task, command, cancellationToken);
                        break;
                    case 4:
                        // 小车放货
                        await DealTaskWithStatus_DownToPutGoods(task, command, cancellationToken);
                        break;

                    default:
                        break;
                }

            
           
            return true;

        }





        /// <summary>
        /// 2.小车取货  命令字  3：取货（上升）
        /// 98 - 结束充电，97 - 开始充电
        /// Update KUn 3.0
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_UpToGetGoods(RMSTasks task, RmsUpToGetGoodsCommand command,CancellationToken cancellationToken)
        {
            await _globalTaskLock1.WaitAsync();
            try
            {
                if (task == null)
                {
                    return;
                }

                #region  1.1 校验当前步骤是不是相等 ook

                var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
                if (curRmstask==null ||curRmstask.status != 2)
                {
                    return;
                }

                #endregion 

                #region  1.校验小任务有没有ook
                var _rmsInstructionsRep = await rmsInstructionsRepository.GetRMSInstructionsByTaskNo(task.Task_no);
                if (_rmsInstructionsRep?.Any() == true)
                {
                    return;
                }

                #endregion

                _logger.LogInformation(1, $"UpToGetGoods****小车取货***{task.pallet_barcode}");

                #region  2.校验车 信息 1.车信息存在不 2.车在不在起点位置 ook
                //取出当前车 在车表中的信息 ok
                var rmsVehicles = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(task.Rms_Id));

                #region  校验车的数据库配置信息
                //当前车在车表中不存在
                if (rmsVehicles == null)
                {
                    var UpdateRemark = "任务丢失小车信息，请手动配置";
                    if (!string.Equals(UpdateRemark, task.remark))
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

                    return;
                }
                #endregion

                #region  校验当前车是不是在取货起点
                //车当前位置不在终点位置  （做校验用 正常到这一步车肯定是在终点的）
                if (task.Start_cell != rmsVehicles.current_cell)
                {
                    var UpdateReamrk = "四向车未到达取货起点，无法生成下降指令，请人工检查四向车当前位置和状态";
                    if (!string.Equals(UpdateReamrk, task.remark))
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

                    return;
                }
                #endregion

                #endregion

                // 插入指令表（四向车坐标可以考虑实时获取，不从数据库里读）
                bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, 3);
                if (insert)
                {
                    var updateRemark = "取货步骤";

                    if (!string.Equals(task.remark, updateRemark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateRemark}",
                            clue = updateRemark,
                            task = task
                        });
                        //task.remark = updateRemark;
                        //_ =await irmstaskRepository.UpdateAsyncRemark(task);
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                string Message = ex.Message + ex.StackTrace;
                _logger.LogInformation("DealTaskWithStatus_UpToGetGoods****异常****" + Message);
                throw new Exception("DealTaskWithStatus_ToStart异常2", ex);
            }
            finally
            {
                _globalTaskLock1.Release();


            }

        }


        /// <summary>
        /// 4.小车放货  命令字4 kevin
        /// 97-充电开始  98 -充电结束
        /// Update KUn 3.0  LJ3 测试过
        /// </summary>
        /// <param name="task"></param>
        private async Task DealTaskWithStatus_DownToPutGoods(RMSTasks task, RmsUpToGetGoodsCommand command, CancellationToken cancellationToken)
        {
            await _globalTaskLock2.WaitAsync();
            try
            {
                if (task ==null)
                {
                    return;
                }

                #region 1.1 校验当前步骤是不是相等
                var curRmstask = await irmstaskRepository.GetRmsTaskByTaskNo(task.Task_no);
                if (curRmstask == null ||curRmstask.status != 4)
                {
                    return;
                }
                #endregion 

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
                    var updateReamrk = "任务丢失小车信息，请手动配置";
                    if (!string.Equals(updateReamrk, task.remark))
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
                #endregion

                #region  3.车当前位置不在终点  （补充一个自动删除任务回退到上一步？）
                //车当前位置不在终点位置  （做校验用 正常到这一步车肯定是在终点的）
                if (task.End_Cell != rmsVehicles.current_cell)
                {
                    var updateRemark = "四向车未到达终点，无法生成下降指令，请人工检查四向车当前位置和状态";
                    if (!string.Equals(task.remark, updateRemark))
                    {
                        await commandBus.Execute(new UpdateRMSTaskClueCommand
                        {
                            clueLog = $"任务号{task.Task_no}{updateRemark}",
                            clue = updateRemark,
                            task = task
                        });
                        //task.remark = updateRemark;
                        //await irmstaskRepository.UpdateAsyncRemark(task);
                    }

                    return;
                }
                #endregion

                #region 4.生成对应的非移动指令
                //充电结束 98    充电开始97  充电任务99
                //if (task.task_kind == 98)
                //{
                //    bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, 6);
                //}
                //else if (task.task_kind == 97)
                //{
                //    bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, 5);
                //}
                //else
                //{
                //    // 插入指令表（四向车坐标可以考虑实时获取，不从数据库里读）
                //    bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, 4);
                //}

                //充电结束 98    充电开始97  充电任务99
                var orderNo = task.task_kind switch
                {
                    98 => 6,
                    97 => 5,
                    _ => 4 // 插入指令表（四向车坐标可以考虑实时获取，不从数据库里读）
                };

                bool insert = await pLogicAlgorithm.GenerateNoMoveInstr(task, orderNo);




                #endregion
            }
            catch (Exception ex)
            {
                //StackTrace st = new();
                //string TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
                // string  Message = ex.Message + ex.StackTrace;
                _logger.LogInformation("DealTaskWithStatus_DownToPutGoods****放货任务生成异常****" + ex.Message);
                throw new Exception("DealTaskWithStatus_DownToPutGoods", ex);
            }
            finally
            {
                _globalTaskLock2.Release();

            }

        }









    }
}
