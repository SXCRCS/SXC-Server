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
    ///Update KUn 3.0 自动充电
    /// </summary>
    public sealed class AutoBatteyCommandHandler(
        ILogger<AutoBatteyCommandHandler> logger,     // 日志
        AutoBettey bettey,
        IRmsvehiclesRepository rmsvehiclesRepository,
        IRMSTaskRepository irmstaskRepository,
        ICellCommonRepository cellCommonRepository,
        CommonOption com,
        ISocketConnection socketConnection
    ) : CommandHandler<AutoBatteyCommand>
    {

        /// <summary>
        /// 处理程序   
        /// 本层充电 
        /// 跨层充电
        /// 自动充电 
        /// </summary>
        public override async Task Handle(AutoBatteyCommand command, CancellationToken cancellationToken)
        {
            #region 自动充电  这块逻辑需要设计
            //6.换层充电最小电量：电量≥75%（=（工作电量+满电量）/2）时，系统只支持同层充电；电量＜75%并打开跨层充电调度策略开关后，支持全局充电调度。
            //5.满电电量：电量≥90%时，充电策略配置为满电自动离开充电桩时，系统自动断开充电，释放充电桩给其他小车；否则一直充电到100%后，自动断开充电，并原地待机；
            //4.工作电量：电量＜60%时，空闲时间大于30s后，触发自动充电任务；电量≥60%时，空闲时间大于60s后，触发自动充电任务；
            //3.低电量报警：电量＜30%时，系统不再分配新任务；空闲小车直接去充电；有任务小车，完成当前任务后，立即执行充电任务；
            //2.低电量保护：电量＜20%时，小车进入低电量保护，自动切换到手动模式，需要遥控到充电位进行手动充电；
            //1.关机保护：电量＜5%时，小车关机保护

            //低电量充电  1.低电量本层充电 2.低电量换层充电

            await bettey.FindIdlecCharging();

            #endregion


            #region 没有充电的 也没有往这走的车  就给当前充电位解锁  ，解锁还要判断他没锁
            //所有充电货位
            //string strAllCharingStation = "01-02-18;02-02-18;03-02-18;04-02-18";
            var chargingPile = com.GetDictValue("AllChargingPositions");
            //所有充电位置
            string strAllCharingStation = chargingPile.ToString();

            //取出所有正在充电的车
            var allBatteingVehical = await rmsvehiclesRepository.GetAllbatteing();

            // 获取正在充电的车辆占用的位置
            var chargingCells = allBatteingVehical.Select(v => v.current_cell).ToList();

            var allStations = strAllCharingStation.Split(';').ToList();

            // 移除被占用的位置，得到可用充电位
            var availableStations = allStations.Except(chargingCells).Where(x=>x!=null && !string.IsNullOrWhiteSpace(x)).ToList();

            //如果有正在往当前充电位走的任务
            var chargingTask = await  irmstaskRepository.SelectAllChargingTask(strAllCharingStation);

            if (chargingTask?.Any() ==true)
            {
                var cellsToExclude = new List<string>();
                foreach (var task in chargingTask)
                {
                    cellsToExclude.Add(task.Start_cell);
                    cellsToExclude.Add(task.End_Cell);
                }
                availableStations = availableStations.Except(cellsToExclude).ToList();
            }


            //当前位置有车  并且当前车没任务也移除充电位置的占用
            //foreach (var cell in availableStations)
            //{
            //    var curHasCar = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(cell);
            //    if (curHasCar != null && curHasCar.Count() !=0 && curHasCar?.FirstOrDefault().rms_id != null)
            //    {
            //        var cellsToExclude = new List<string>();
            //        var taskCont = await irmstaskRepository.GetRmsAvoidTaskByVheNO(curHasCar.FirstOrDefault().rms_id);
            //        if (taskCont.Count ==0)
            //        {
            //            cellsToExclude.Add(curHasCar.FirstOrDefault().rms_id.ToString());
            //            availableStations = availableStations.Except(cellsToExclude).ToList();
            //        }
            //    }
            //}
           


            //没有车充电的货位
            foreach (var item in availableStations)
            {
                //判断没车往这走
                var counttask = await irmstaskRepository.SelectEndCellTasK(item);
                if (counttask.Count() == 0)
                {
                    //解锁货位表
                    var res = await cellCommonRepository.UpdateAsyncCellStatus(item, 1, 0);
                    if (res)
                    {
                        await socketConnection.Broadcast(item, new JObject() { ["loaded"] = 0, ["state"] = "offline" });

                    }

                }
            }

            #endregion
        }
    }
}
