using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收解锁货位。
    /// KingKUn 1.0 Step8/8.1：Index=20，先于写车表(30)；解锁走 CellLease 升序。
    /// 【旧】与 UpdateRmsVhicle 同为 Index=40，扇出顺序不定，易与调度交叉抢锁。
    /// </summary>
    [EventHandlerIndex(20)]
    public sealed class AutoReceiveFourEventHandler_UpdateCellLocked(
        ILogger<AutoReceiveFourEventHandler_UpdateCellLocked> logger, // 日志
        IRmsInstructionsRepository rmsInstructionsRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        ICellCommonRepository cellCommonRepository,
        IDeviceRepository deviceRepository,
        IServiceProvider serviceProvider,
        IRMSTaskRepository rMSTaskRepository,
        IRmsChangeLayerRepository rmsChangeLayer,
        GuidS guidS,
        CGetInfo cGetInfo,
        // KingKUn 1.0 Step8：占格统一入口
        CellLeaseService cellLeaseService
    //ICommandBus commandBus
    ): EventHandler<AutoReceiveFourEvent>
    {
        /// <summary>
        /// 修改货位表
        /// </summary>
        ///    private readonly object _lock = new object();
        ///    
        private bool _isProcessing = false;
        private readonly object _lock = new object();
        public override async Task Handle(AutoReceiveFourEvent @event, CancellationToken cancellationToken)
        {
            // KingKUn 1.0 Step8.1：仅处理默认车态/解锁扇出；Status/ChargeEnd 走各自 Handler
            if (@event == null || !string.IsNullOrEmpty(@event.EventName))
            {
                return;
            }

            if (@event.instr !=null )
            {
                //logger.LogInformation("进入外层条件：@event和@event.instr均不为null");
                string currentKey = $"{@event.CommandID}_{@event.strCurrentCell}_{@event.intDevice}";

                //  过滤重复：和上一次完全相同则直接返回
                lock (_lock)
                {
                    if (currentKey == @event.oldlastRequestKey || _isProcessing)
                    {
                        //logger.LogInformation("触发lock块返回：重复请求或正在处理");
                        return; // 重复请求或正在处理中，直接过滤
                    }
                    // 更新上一次的标识
                    //@event.oldlastRequestKey = currentKey;
                    _isProcessing = true;
                }

                try
                {

                    //for (int i = 0; i < 3; i++)
                    //{
                    //    try
                    //    {
                            //取出货位表中对应的RCS自己用的货位号
                            string strRealCellCode = @event.CurTotalH.cell_code;
                            //取出当前小任务

                            var instr = @event.instr.FirstOrDefault();

                            if (instr != null)
                            {

                                #region  换层任务 给提升机解锁
                                //加锁考虑在车任务完成时候加
                                //1.判断当前任务类型是换层任务
                                //2.取出换层的提升机编号  判断当前任务的起点和终点  肯定有一个是提升机 确定提升机号  
                                //3.判断当前任务是进提升机 还是出提升机  进提升机 判断当前位置是不是在提升机  在提升机  给提升机写 5-入车完成信号
                                //4.出提升机，判断车不在提升机内 给提升机写 6-出车完成信号
                                if (instr.CommandType == 5 && @event.intDevice == instr.rms_no)
                                {

                                    //查出当前小任务号对应的大任务

                                    var rmsTaskChangeLayer = await rMSTaskRepository.GetRMSTaskNo(instr.task_no);

                                    //当前小任务的起点
                                    string strStartCell = instr.start_cell;

                                    string strEndCell = instr.end_cell;
                                    int intVehical = instr.rms_no;
                                    //判断下层  当前任务层  就取当前任务层提升机
                                    int intLayer = Convert.ToInt32(strStartCell.Substring(0, 2));
                                    //取出提升机对应层
                                    string strCoord = $"coord{intLayer}";
                                    //车当前位置
                                    string strCurrentCellChangeLayer = strRealCellCode;
                                    //  var deviceHoist = (await deviceRepository.GetDevices()).Where(d => d.Parameter.Value<string>("connection") == command.ConnectionType).ToDictionary(d => d.Id, d => d);
                                    //任务起点是提升机
                                    //var sdeviceHoist = (await deviceRepository.GetDevices()).Where(d => d.Type == DeviceType.Elevator && (d.Parameter.Value<string>(strCoord) == strStartCell)).ToList();
                                    //有没有当前换层任务的提升机
                                    var sdeviceHoist = (await deviceRepository.GetDevices(DeviceType.Elevator)).Where(d => d.Parameter.Value<string>(strCoord) == strStartCell).ToList();
                                    //任务终点是提升机 
                                    //  var edeviceHoist = (await deviceRepository.GetDevices()).Where(d => d.Type == DeviceType.Elevator && (d.Parameter.Value<string>(strCoord) == strEndCell)).ToList();
                                    //出提升机
                                    if (sdeviceHoist?.Any() == true )
                                    {
                                        //提升机号
                                        int intLiftNumber = Convert.ToInt32((sdeviceHoist.First()).Id);

                                        string strConveyor = $"conveyor{intLayer}";
                                        //当前提升机的站台号
                                        string strCurLiftCoorNo = sdeviceHoist.First().Parameter.Value<string>(strConveyor);
                                        //当前提升机层号对应的码值
                                        string strCurLiftCoor = sdeviceHoist.First().Parameter.Value<string>(strCoord);

                                        //除掉层 因为提升机只有一层的码值  
                                        if (strCurrentCellChangeLayer != strCurLiftCoor && strCurrentCellChangeLayer.Substring(2) != strCurLiftCoor.Substring(2))
                                        {
                                            if (rmsTaskChangeLayer.ChangerLayerLockedOut != 6)
                                            {
                                                //给当前提升机写 6  
                                                // 获取设备信息
                                                var device = await deviceRepository.GetDevice(intLiftNumber.ToString());
                                                if (device == null)
                                                {
                                                    return;
                                                }
                                                // 写入下位机   不await  不影响主线程  
                                                //_ = (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                                                //    .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(device, null, InstructionHeader.Flag6))
                                                //    .ContinueWith(t =>
                                                //    {
                                                //        if (t.IsFaulted)
                                                //        {
                                                //            logger.LogInformation("出提升机解锁异常" + t.Exception.ToString());
                                                //        }
                                                //    });
                                                var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                                                    .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(device, null, InstructionHeader.Flag6)).ContinueWith(t => t.Exception, cancellationToken);
                                                if (exception != null)
                                                {
                                                    logger.LogInformation("出提升机解锁异常" + exception.ToString());
                                                }

                                                //.ContinueWith(t =>
                                                //{
                                                //    if (t.IsFaulted)
                                                //    {
                                                //        logger.LogInformation("出提升机解锁异常" + t.Exception.ToString());
                                                //    }
                                                //});

                                                //更新当前大任务提升机出车锁
                                                await rMSTaskRepository.updateChangerLayerLockedOut(rmsTaskChangeLayer.Task_no);

                                                //把当前车对应换层锁释放了
                                                await rmsChangeLayer.UpdateVehicleLocked(intVehical,0,0);
                                            }

                                        }
                                    }
                                }


                                #endregion

                        

                                //var lockedCell = string.Join(";", instr.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries));


                                var lockedCell = string.Join(";", instr.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct());
                                var cacheLockedstr = instr.Cache_locked_cell;
                                if (instr.Cache_locked_cell != null && cacheLockedstr.Contains(lockedCell)&& cacheLockedstr != "-" && cacheLockedstr.Length >7)
                                {
                                    lockedCell = string.Join(";", cacheLockedstr.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct());
                                }
                                logger.LogInformation(1, "清除锁定新增奇葩想法进来了正常锁" + lockedCell);
                                bool allowed =false;
                                #region 残留取货锁清除
                                if (lockedCell !=null && allowed)
                                {
                                    var cellParts = lockedCell.Split(';', StringSplitOptions.RemoveEmptyEntries);

                                    string secondValue = cellParts.Length >= 2 ? cellParts[1] : string.Empty;

                                    bool needCheckStartOrEndHaveCar = false;
                                    var _count = await rmsInstructionsRepository.SelectByTaskNo(instr.task_no);
                                    var count = _count.Count();
                                    if (count ==1)
                                    {
                                        needCheckStartOrEndHaveCar = true;
                                    }

                                    if (@event.CommandState <= 4 && @event.CommandState != 0 && instr.task_kind == 3 && lockedCell != null && secondValue == strRealCellCode && needCheckStartOrEndHaveCar)
                                    {
                                        // 取出当前车锁定的所有货位
                                        var curVehicleLocked = await cellCommonRepository.SelectCellLockedExceptSelf(instr.rms_no);
                                        logger.LogInformation(1, "清除锁定新增奇葩想法进来了玩什么啊啊啊");
                                        if (curVehicleLocked.Count() > 0)
                                        {
                                            // 将当前lockedCell转换为集合以便检查
                                            var lockedCellSet = new HashSet<string>(lockedCell.Split(';', StringSplitOptions.RemoveEmptyEntries));
                                            var newCells = new List<string>();

                                            foreach (var curVehicleLockedItem in curVehicleLocked)
                                            {

                                                // 1. 去除当前货位的前后空格
                                                var cellCode = curVehicleLockedItem.cell_code?.Trim() ?? string.Empty;
                                                if (string.IsNullOrEmpty(cellCode))
                                                    continue;

                                                if (!lockedCellSet.Contains(cellCode))
                                                {
                                                    newCells.Add(cellCode); // 添加处理后的货位
                                                    lockedCellSet.Add(cellCode); // 标记为已存在，避免重复
                                                }

                                            }

                                            // 先拼接新增的货位，再拼接原来的货位
                                            var newCellsStr = string.Join(";", newCells);
                                            logger.LogInformation(1, "清除锁定新增奇葩想法进来了多余" + newCellsStr);
                                            lockedCell = string.IsNullOrEmpty(newCellsStr) ? lockedCell : string.IsNullOrEmpty(lockedCell) ? newCellsStr : $"{newCellsStr};{lockedCell}";
                                            logger.LogInformation(1, "清除锁定新增奇葩想法进来了" + lockedCell);
                                        }
                                    }
                                }

                                #endregion



                                //var lockedCell = instr.locked_cell;
                                //世仓复位也报4
                                //bool clearLocked = false;
                                if (lockedCell != null && @event.CommandState <= 4 && @event.CommandState != 0&& lockedCell != "-")
                                {
                                    logger.LogInformation(1, $"订阅解锁当前位置1：{strRealCellCode}");
                                    var currentCellInLockedCellLocat = lockedCell.IndexOf(strRealCellCode);
                                    logger.LogInformation(1,$"IndexOf结果:{currentCellInLockedCellLocat}");
                                    if (currentCellInLockedCellLocat != -1 && currentCellInLockedCellLocat !=0)
                                    {




                                        #region 初始化 延迟加载
                                        if (cGetInfo._ModifyDeviceInfo == null)
                                        {
                                            cGetInfo._ModifyDeviceInfo ??= new Dictionary<int, MDeviceModify>();
                                        }
                                        if (cGetInfo.GetModifyDeviceInfo(@event.intDevice) == null)
                                        {
                                            MDeviceModify  mDeviceModify = new MDeviceModify();
                                            mDeviceModify.CheackLocked = "";
                                            mDeviceModify.DeviceIndex = @event.intDevice;
                                            if (cGetInfo._ModifyDeviceInfo.ContainsKey(@event.intDevice) == false)
                                            {
                                                cGetInfo._ModifyDeviceInfo.TryAdd(@event.intDevice, mDeviceModify);
                                                logger.LogInformation(1,$"_ModifyDeviceInfo***初始化成功1：{@event.intDevice}");
                                            }
                                        }
                                        #endregion

                                        var devinfoM = cGetInfo.GetModifyDeviceInfo(@event.intDevice);
                                        //if (@event.CommandState == 4 )
                                        //{
                                        //    devinfoM.CheackLocked = "";
                                        //    logger.LogInformation(1, "订阅解锁Four订阅部分完成清除内存");
                                        //}
                                         if (@event.CommandState == 4 && devinfoM != null)
                                         {
                                             devinfoM.CheackLocked = "";
                                             logger.LogInformation(1, "订阅解锁Four订阅部分完成清除内存");
                                         }
                                         if (devinfoM == null)
                                         {
                                             return;
                                         }
                                        logger.LogInformation(1, "订阅解锁Four订阅部完成解锁内存:" + devinfoM.CheackLocked+"***设备号***"+ @event.intDevice.ToString());

                                         
                                        StringBuilder sb = new StringBuilder();
                                        var needReleaseCell = lockedCell.Substring(0, currentCellInLockedCellLocat);
                                        logger.LogInformation(1, "订阅开始进行解锁解锁:" + needReleaseCell);
                                        if (!string.IsNullOrEmpty(needReleaseCell))
                                        {
                                            logger.LogInformation(1, "订阅进入解锁方法:" + needReleaseCell);
                                            string[] lockCells = new HashSet<string>(needReleaseCell.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToArray();

                                            // =====================================================================
                                            // KingKUn 1.0 Step8：升序解锁（治 Receive↔Schedule 行锁交叉）
                                            // 【旧】按路径前缀数组顺序逐点 UpdateRunStatusRms
                                            // 【新】同一批点强制 cell_code 升序，经 CellLeaseService
                                            // 回退：CellLeaseService.UseSortedUnlock=false → 走下方 else 旧循环
                                            // =====================================================================
                                            if (CellLeaseService.UseSortedUnlock)
                                            {
                                                var already = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                                if (!string.IsNullOrEmpty(devinfoM.CheackLocked))
                                                {
                                                    foreach (var c in devinfoM.CheackLocked.Split(';', StringSplitOptions.RemoveEmptyEntries))
                                                    {
                                                        already.Add(c);
                                                    }
                                                }

                                                var released = await cellLeaseService.UnlockCellsSortedAsync(
                                                    @event.intDevice,
                                                    lockCells,
                                                    already,
                                                    @event.CommandState);

                                                if (released.Count > 0)
                                                {
                                                    foreach (var c in released)
                                                    {
                                                        sb.Append(";").Append(c);
                                                    }
                                                }
                                            }
                                            else
                                            {
                                                // KingKUn 1.0 Step8 回退：原路径顺序解锁
                                                for (int k = 0; k < lockCells.Length; k++)
                                                {
                                                    bool ifKevin = true;
                                                    string currentCell = lockCells[k];
                                                    if (!string.IsNullOrEmpty(devinfoM.CheackLocked))
                                                    {
                                                        if (devinfoM.CheackLocked.Contains(currentCell))
                                                        {
                                                            ifKevin = false;
                                                        }
                                                    }
                                                    if (!ifKevin)
                                                    {
                                                        continue;
                                                    }
                                                    var guidK = await cellCommonRepository.GetGuid(currentCell, @event.intDevice);
                                                    if (string.IsNullOrEmpty(guidK))
                                                    {
                                                        logger.LogInformation(1, "订阅解锁失败,guid是null** 需要解锁货位:" + needReleaseCell);
                                                        continue;
                                                    }
                                                    var newGuid = guidS.GenerateGuidWithoutHyphens();
                                                    var re = await cellCommonRepository.UpdateRunStatusRms(0, @event.intDevice, currentCell, guidK, newGuid);
                                                    if (!re)
                                                    {
                                                        continue;
                                                    }
                                                    logger.LogInformation(1, "订阅解锁Four订阅部分解锁:" + needReleaseCell);
                                                    if (re && @event.CommandState != 4)
                                                    {
                                                        sb.Append(";").Append(currentCell);
                                                        logger.LogInformation(1, "订阅解锁内存SB部分:re***" + re.ToString()+"***车号***"+ @event.intDevice+"***SB***"+ sb.ToString());
                                                    }
                                                }
                                            }

                                            // ---------------------------------------------------------------------------
                                            // 【旧·KingKUn1.0 Step8 注释保留】路径序逐点解锁（已迁入上方 if/else）
                                            // for (int k = 0; k < lockCells.Length; k++)
                                            // {
                                            //     bool ifKevin = true;
                                            //     string currentCell = lockCells[k];
                                            //     if (!string.IsNullOrEmpty(devinfoM.CheackLocked))
                                            //     {
                                            //         if (devinfoM.CheackLocked.Contains(currentCell))
                                            //         {
                                            //             ifKevin = false;
                                            //         }
                                            //     }
                                            //     if (!ifKevin) { continue; }
                                            //     var guidK = await cellCommonRepository.GetGuid(currentCell, @event.intDevice);
                                            //     if (string.IsNullOrEmpty(guidK)) { continue; }
                                            //     var newGuid = guidS.GenerateGuidWithoutHyphens();
                                            //     var re = await cellCommonRepository.UpdateRunStatusRms(0, @event.intDevice, currentCell, guidK, newGuid);
                                            //     if (!re) { continue; }
                                            //     if (re && @event.CommandState != 4) { sb.Append(";").Append(currentCell); }
                                            // }
                                            // ---------------------------------------------------------------------------

                                            #region  优化测试部分
                                            //测试部分代码   优化逻辑
                                            string currentValue = devinfoM.CheackLocked ?? "";
                                            string sbValue = sb.ToString();
                                            if (!string.IsNullOrEmpty(currentValue) && !string.IsNullOrEmpty(sbValue))
                                            {
                                                // 两者都有值，用分号分隔
                                                devinfoM.CheackLocked = currentValue + sbValue;
                                            }
                                            else if (!string.IsNullOrEmpty(sbValue))
                                            {
                                                // 只有StringBuilder有值
                                                devinfoM.CheackLocked = sbValue;
                                            }
                                            cGetInfo.ModifySetDeviceInfo(devinfoM);
                                            logger.LogInformation(1, "订阅解锁Four订阅部分解锁内存:" + devinfoM.CheackLocked+"***设备号***"+ @event.intDevice.ToString());

                                            #endregion
                                        }
                                        return;
                                    }
                                }
                            }

                        //}
                        //catch (SqlException ex) when (ex.Number == 1205 && i < 2)
                        //{
                        //    await Task.Delay(100 * (i + 1)); // 死锁重试
                        //    logger.LogInformation(1, "订阅解锁Four订阅部分解锁内存***死锁重试");
                        //    throw new Exception("订阅解锁Four订阅部分解锁", ex);
                        //}

                    //}
                }
                catch (Exception ec)
                {
                    logger.LogInformation(1, "AutoReceiveFourEventHandler_UpdateCellLocked****异常****"+ ec.Message);
                    //throw new Exception("AutoReceiveFourEventHandler_UpdateCellLocked", ec);
                    //Update KUn 105.0: 统一再抛，交给 CommandBus
                    throw;
                }
                finally
                {
                    lock (_lock)
                    {
                        _isProcessing = false;
                    }

                }

              
            }
        
        }
    }
}
