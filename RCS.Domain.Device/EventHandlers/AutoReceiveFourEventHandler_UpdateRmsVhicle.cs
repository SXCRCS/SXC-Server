using Google.Protobuf.WellKnownTypes;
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
using System.Diagnostics.Tracing;
using System.Linq;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.EventHandlers
{
    /// <summary>
    /// 接收后镜像写车表。
    /// KingKUn 1.0 Step8.1：Index=30，排在解锁(20)之后；门控以 VehicleRuntimeStore 为准。
    /// </summary>
    [EventHandlerIndex(30)]
    public sealed class AutoReceiveFourEventHandler_UpdateRmsVhicle(
        ILogger<AutoReceiveFourEventHandler_UpdateRmsVhicle> logger, // 日志
           IRmsvehiclesRepository rmsvehiclesRepository,
           IWcsDevieRepository wcsDevieRepository,
           IDeviceRepository deviceRepository
    ) : EventHandler<AutoReceiveFourEvent>
    {
        /// <summary>
        /// 修改小任务当前位置
        /// </summary>
        /// 


        private readonly object _lock = new object();
        public override async Task Handle(AutoReceiveFourEvent @event, CancellationToken cancellationToken)
        {
            // KingKUn 1.0 Step8.1：仅默认扇出写车表；带 EventName 的切点事件跳过
            if (@event == null || !string.IsNullOrEmpty(@event.EventName))
            {
                return;
            }

            if (@event.rms_Vehicles !=null)
            {

                string currentKey = $"{@event.CurTotalH.cell_code}_{@event.intFaultStatus}_{@event.rms_Vehicles.rms_status}_{@event.intDevice}_{@event.strCurrentCell}_{@event.rms_Vehicles.battey}_{@event.rms_Vehicles.batteing}_{@event.rms_Vehicles.hand_status}";
                // 过滤重复更新（与上一次完全相同则跳过）
                lock (_lock)
                {
                    if (currentKey == @event.lastKey) return;
                    //@event.lastKey = currentKey;
                }

                @event.rms_Vehicles.current_cell = @event.CurTotalH.cell_code;
                //报警码state   0故障  1正常
                if (@event.intFaultStatus == 0)
                {
                    @event.rms_Vehicles.rms_status = 30;
                    //报警更新

                    if (@event.FaulteOld != @event.FaulteTotal && (@event.intFaultCode1 != 0 || @event.intFaultCode2 != 0))
                    {
                        //修改状态和时间
                        await wcsDevieRepository.UpdateDeviceState(@event.intDevice, @event.FaulteTotal);
                        logger.LogInformation(1, "修改车表状态****设备号***" + @event.intDevice.ToString() + "****DeviceStatus****" + @event.FaulteTotal);
                    }

                }
                else
                {
                    //0 是空闲 1 是运行  转到上位机 1是待机  2 是运行
                    @event.rms_Vehicles.rms_status = @event.rms_Vehicles.rms_status switch
                    {
                        0 => 1,
                        1 => 2
                    };

                    if (@event.FaulteOld != null && !string.IsNullOrEmpty(@event.FaulteOld))
                    {
                        string[] arr = @event.FaulteOld.Split(";");
                        for (int i = 0; i < arr.Length; i++)
                        {
                            int intError = Convert.ToInt32(arr[i]);
                            var timestamp = DateTime.Now;
                            await deviceRepository.ArchiveError(@event.intDevice.ToString(), intError, timestamp, timestamp);
                            logger.LogInformation(1, "四向车报警复位记录" + intError.ToString() + "***设备号***" + @event.intDevice.ToString());
                        }

                    }
                }

                //for (int i = 0; i < 3; i++)
                //{
                //    try
                //    {
                //        await rmsvehiclesRepository.updateRmsvehicleTable(@event.rms_Vehicles, @event.intDevice, @event.strCurrentCell);
                //        break; // 成功则退出重试
                //    }
                //    catch (SqlException ex) when (ex.Number == 1205 && i < 2)
                //    {
                //        await Task.Delay(100 * (i + 1)); // 死锁重试
                //        logger.LogInformation(1, "AutoReceiveFourEventHandler_UpdateRmsVhicle****车表死锁***"+ ex.Message);
                //    }
                //}


                //Update KUn 105.0: 去掉同事务死锁短重试，失败直接抛给 CommandBus
                //for (int i = 0; i < 3; i++)
                //{
                //    try
                //    {
                //        await rmsvehiclesRepository.updateRmsvehicleTable(@event.rms_Vehicles, @event.intDevice, @event.strCurrentCell);
                //        break; // 成功则退出重试
                //    }
                //    catch (SqlException ex) when (ex.Number == 1205 && i < 2)
                //    {
                //        await Task.Delay(100 * (i + 1)); // 死锁重试
                //        logger.LogInformation(1, "AutoReceiveFourEventHandler_UpdateRmsVhicle****车表死锁***"+ ex.Message);
                //    }
                //}
                await rmsvehiclesRepository.updateRmsvehicleTable(@event.rms_Vehicles, @event.intDevice, @event.strCurrentCell);


                //对车表进行Update
                //await rmsvehiclesRepository.updateRmsvehicleTable(@event.rms_Vehicles, @event.intDevice, @event.strCurrentCell);
            }
        
        }
    }
}
