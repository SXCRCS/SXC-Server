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
using Mysqlx.Crud;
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
    /// Kevin 获取T_DEVICE_TASK 表中四向车的任务插入到 rms_tasks
    /// </summary>
    public sealed class AutoChangeLayerTaskCommandHandler(
        ILogger<AutoChangeLayerTaskCommandHandler> logger,     // 日志
         IInterfaceService interfaceService,
         IRMSTaskRepository rMSTaskRepository,
         IRmsvehiclesRepository rmsvehiclesRepository,
         IRmsChangeLayerRepository rmsChangeLayer,
         AutoBettey autoBettey,
         CommonOption common,
         IServiceProvider serviceProvider,
         CGetInfo cGetInfo,
         IV_DeviceMainRepository v_DeviceMainRepository,
         CommonOption com
    ) : CommandHandler<AutoChangeLayerTaskCommand>
    {

        /// <summary>
        /// 处理程序   
        /// 获取T_BASE_TASK表中的任务 
        /// 状态是sent的 四向车任务 
        /// 插入成功后  更新T_DEVICE_TASK  状态变成running
        /// 
        /// 1.自动换层和 2.自动充电
        /// 单次只迁出1台车
        /// </summary>

        public override async Task Handle(AutoChangeLayerTaskCommand command, CancellationToken cancellationToken)
        {
            var SafetyDoorPoint = common.GetDictValue("货位层数");
            int intLayer = Convert.ToInt32(SafetyDoorPoint);

            var SafetyLaycount = common.GetDictValue("允许换层");
            int allowLayerCount = Convert.ToInt32(SafetyLaycount);


            //Update KUn 5.0 增加换层全局互斥：已有换层进行中时，本次不在触发（保证同一时刻只有一台车在换层）
            var pendingChangeLayerTasks = (await interfaceService.SyncOutput("WMS", "LoadChangeLayer", null, null, null) as IEnumerable<JObject>)?.ToList() ?? [];
            if (pendingChangeLayerTasks.Count >0)
            {
                logger.LogInformation(1, "AutoChangeLayerTaskCommandHandler****已有换层任务进行中,跳过本次调度****任务数:"+pendingChangeLayerTasks.Count);
                return;
            }
            var lockedVehciles = await rmsChangeLayer.selectChangerLayerLocked();
            if (lockedVehciles is { Count:>0})
            {
                logger.LogInformation(1, "AutoChangeLayerTaskCommandHandler****已有换层锁车,跳过本次调度****锁车数:" + lockedVehciles.Count);
                return;
            }




            //每层任务数 ok
            var layerTasks = new Dictionary<int, int> { };
            //每层空闲车数 爱豆 ok
            var idleVehiclesByLayer = new Dictionary<int, List<string>> { };
            // 新增：存储每层总车辆数（含空闲/非空闲，用于层计算保留空车） ok
            var totalVehiclesByLayer = new Dictionary<int, int> { };
            //不做换层的安全区
            List<int> safetyLayers = new List<int>();

            for (int i = 1; i <= intLayer; i++)
            {
                #region  注释
                //当前层所有任务
                //var count = await rMSTaskRepository.GetAllOutTasK(i);
                //当前层所有出库移库任务数  通过四向车任务表
                //var count = await rMSTaskRepository.GetAllJustOutTasK(i);
                //if (count?.Any() == true)
                //{
                //    layerTasks.Add(i, count.Count());
                //}
                //else
                //{
                //    layerTasks.Add(i, 0);
                //}
                #endregion

                var count = await rMSTaskRepository.GetAllJustOutTasK(i);
                layerTasks.Add(i, count?.Any() is true ? count.Count() : 0);

                //取处当前层的入库任务 任务类型是1  终点站台是 是到当前层的
                var inTaskCount = await interfaceService.SyncOutput("WMS", "InLayerCount", null, null, i);

                #region 注释
                //if (inTaskCount !=null && Convert.ToInt32(inTaskCount)>0)
                //{
                //    var tatalCount = Convert.ToInt32(inTaskCount) + layerTasks[i];
                //    layerTasks[i]= tatalCount;
                //}
                #endregion

                layerTasks[i] += int.TryParse(inTaskCount?.ToString(), out var Inc) && Inc > 0 ? Inc : 0;

                //临时存值
                var layer2Vehicles = new List<string> { };

                //当前层所有的车 
                var curvehicles = (await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(i)).ToList();

                //剔除当前层所有换层的车数 换层任务 5  CONTROL_REMARK 是车号   ChageLayerCount

                var changeLayerCount = await interfaceService.SyncOutput("WMS", "ChageLayerCount", null, null, i);

                #region 注释
                //int intVehicleCount = Convert.ToInt32(changeLayerCount?.ToString());
                //int intTotalCount = 0;
                //if (curvehicles?.Any() == true)
                //{
                //    intTotalCount = curvehicles.Count + intVehicleCount;
                //}
                //totalVehiclesByLayer[i] = intTotalCount;
                #endregion

                //当前层总车数
                totalVehiclesByLayer[i] = (curvehicles?.Count ?? 0) + (changeLayerCount is null ? 0 : Convert.ToInt32(changeLayerCount));

                //当前层被禁用的车不算数
                int intForbiddenVehicle = await rmsvehiclesRepository.GetAllForBiddenCar(i);
                totalVehiclesByLayer[i] = totalVehiclesByLayer[i] - intForbiddenVehicle;

                #region
                //var carcount = 0;

                //if (i == 1)
                //{
                //    foreach (var curvehiclesItem in curvehicles)
                //    {

                //        if (curvehicles?.Any() == true)
                //        {
                //            carcount = curvehicles.Count;
                //            if ("01-01-17;01-01-06".Contains(curvehiclesItem.current_cell) && i == 1)
                //            {
                //                carcount = carcount - 1;
                //            }
                //        }
                //    }
                //    // 记录当前层总车辆数
                //    totalVehiclesByLayer[i] = curvehicles?.Any() == true ? carcount : 0;
                //}
                //else
                //{
                //    // 记录当前层总车辆数
                //    totalVehiclesByLayer[i] = curvehicles?.Any() == true ? curvehicles.Count : 0;
                //}
                #endregion


                var allowChangeLayerPower = common.GetDictValue("允许换层电量");
                int layerChangeAllowed = Convert.ToInt32(allowChangeLayerPower);
                //取出当前层所有任务
                var curvehiclesCount = (await rMSTaskRepository.GetAllOutTasK(i)).Count();

                #region 备用
                //if (curvehicles is null || !curvehicles.Any())
                //{
                //    continue;
                //}


                //foreach (var item in curvehicles)
                //{
                //    if (item.auto != 1 || item.batteing != 0 || item.connected != 1)
                //        continue;

                //    // 2. 获取设备信息
                //    var deviceInfo = cGetInfo.GetDeviceInfo(item.rms_id);
                //    if (deviceInfo is null || deviceInfo.BatteryStatus <= layerChangeAllowed || deviceInfo.FaultState != 1)
                //        continue;

                //    // 3. 数据库查询（最慢的放最后）
                //    var currVehicleTaskCount = await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id);

                //    // 4. 最终条件判断
                //    if (curvehiclesCount <= allowLayerCount && currVehicleTaskCount.Count == 0)
                //    {
                //        layer2Vehicles.Add(item.rms_id.ToString());
                //    }
                //}
                #endregion

                //取出当前层所有空闲车
                if (curvehicles is null || !curvehicles.Any())
                {
                    continue;
                }

                foreach (var item in curvehicles.Where(x => x.auto is 1 && x.batteing is 0 && x.connected is 1))
                {
                    if (cGetInfo.GetDeviceInfo(item.rms_id) is { } dev
                        && dev.BatteryStatus > layerChangeAllowed
                        && dev.FaultState is 1
                        && curvehiclesCount <= allowLayerCount
                        && await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id) is { Count: 0 })
                    {
                        layer2Vehicles.Add(item.rms_id.ToString());
                    }
                }



                #region  注释
                //if (curvehicles?.Any() == true)
                //{
                //    foreach (var item in curvehicles)
                //    {
                //        //判断当前车没任务 并且 车 所在层 都没任务

                //        //取出空闲车
                //        //当前层所有没任务的车 
                //        //并且当前车没在充电 不报警
                //        var deviceInfo = cGetInfo.GetDeviceInfo(item.rms_id);
                //        //当前车 无任务
                //       var currVehicleTaskCount = await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id);
                //        //if ( totalVehiclesByLayer[i] >= Laycount)
                //        //{
                //        //    Laycount = Laycount -1 ;
                //        //}

                //        if (curvehiclesCount <= allowLayerCount && deviceInfo.BatteryStatus > 40 && deviceInfo.FaultState == 1 && item.auto == 1 && item.batteing ==0 && item.connected == 1 && currVehicleTaskCount.Count==0)
                //        {
                //            layer2Vehicles.Add(item.rms_id.ToString());
                //        }
                //    }
                //}
                #endregion


                //判断当前层有  有没有换层  有换层到当前层的任务 就不再进行换层 LoadChangeLayer
                //还要剔除 换层走的车 剔除
                //一台车只能有一个换层任务
                var tasks = await interfaceService.SyncOutput("WMS", "LoadChangeLayer", null, null, null) as IEnumerable<JObject>;

                #region 
                //if (tasks?.Any() == true)
                //{
                //    foreach (var item in tasks)
                //    {
                //        var original = item.Value<string>("Original");
                //        var destination = item.Value<string>("Destination");
                //        var remark = item.Value<string>("Remark");
                //        if (Convert.ToInt32(destination.Substring(0,2)) == i)
                //        {
                //            if (remark !=null && !layer2Vehicles.Contains(remark))
                //            {
                //                layer2Vehicles.Add(remark);
                //                //totalVehiclesByLayer[i] = totalVehiclesByLayer[i] + 1;
                //            }

                //        }
                //        if (Convert.ToInt32(original.Substring(0, 2)) == i)
                //        {
                //            if (remark != null && !layer2Vehicles.Contains(remark))
                //            {
                //                layer2Vehicles.Remove(remark);
                //            }
                //        }
                //    }
                //}
                #endregion

                if (tasks is { } && tasks.Count() !=0) { continue; }
                //拼豆
                foreach (var item in tasks)
                {
                    if (item.Value<string>("Remark") is not { } remark) continue;
                    var dest = item.Value<string>("Destination");
                    var orig = item.Value<string>("Original");

                    //if (dest?.Length >= 2 && int.Parse(dest[0..2]) == i && !layer2Vehicles.Contains(remark))
                    //{
                    //    layer2Vehicles.Add(remark);
                    //}
                    if (dest is { Length: >= 2 } && int.TryParse(dest.AsSpan(0, 2), out var dl) && dl == i && !layer2Vehicles.Contains(remark))
                    {
                        layer2Vehicles.Add(remark);
                    }

                    if (orig?.Length >= 2 && int.Parse(orig[0..2]) == i)
                    {
                        layer2Vehicles.Remove(remark);
                    }
                }

                idleVehiclesByLayer.TryAdd(i, layer2Vehicles);
            }

            #region 配置参数 
            //资源紧张时单一层最大车辆数
            var MaxVehiclesPerLayerInScarceG = common.GetDictValue("MaxVehiclesPerLayerInScarce");
            int MaxVehiclesPerLayerInScarceGG = int.TryParse(MaxVehiclesPerLayerInScarceG, out var countt) && countt > 0 ? countt : 2;
            //高负载阈值(任务数/空闲车辆数) 可以是小数   理解为单个车辆当前干多少个活 你觉得他是正常压力  评判下你当牛马的心喽 
            var HighLoadThresholdFF = common.GetDictValue("HighLoadThreshold");
            double HighLoadThresholdG = double.TryParse(HighLoadThresholdFF, out var HighLoadThresholdF) && HighLoadThresholdF > 0 ? HighLoadThresholdF : 1.5;
            //低负载阈值  新松值 是1
            var LowLoadThresholdFF = common.GetDictValue("LowLoadThreshold");
            double LowLoadThresholdG = double.TryParse(LowLoadThresholdFF, out var LowLoadThresholdF) && LowLoadThresholdF > 0 ? LowLoadThresholdF : 0.8;
            //每层最大车辆数  
            var MaxVehiclesPerLayerFF = common.GetDictValue("MaxVehiclesPerLayer");
            int MaxVehiclesPerLayerGG = int.TryParse(MaxVehiclesPerLayerFF, out var MaxVehiclesPerLayerF) && MaxVehiclesPerLayerF > 0 ? MaxVehiclesPerLayerF : 3;
            //任务数临界值 当前层任务数多少算有压力
            var CriticalTaskThresholdFF = common.GetDictValue("CriticalTaskThreshold");
            int CriticalTaskThresholdGG = int.TryParse(CriticalTaskThresholdFF, out var CriticalTaskThresholdF) && CriticalTaskThresholdF > 0 ? CriticalTaskThresholdF : 10;
            //当前系统总车数
            var totalVehicesCig = common.GetDictValue("总车数");
            int TotalVehicles = int.TryParse(totalVehicesCig, out var totalVehicesCigT) && totalVehicesCigT > 0 ? totalVehicesCigT : 1;                 // 总车辆数
            //有任务层至少保留的空车数量 有任务的层至少保留1台建议哈   你看你当前层压力大不大  全看你 他干10个活  干20个活还是干100个 你Decision
            var MinIdleVehiclesOnTaskLayer = common.GetDictValue("MinIdleVehiclesOnTaskLayer");
            int MinVehiclesPerActiveLayer = int.TryParse(MinIdleVehiclesOnTaskLayer, out var MinIdleVehiclesOnTaskLayerT) && MinIdleVehiclesOnTaskLayerT > 0 ? MinIdleVehiclesOnTaskLayerT : 1;

            //任务高峰值 当前层任务超过多少就是压力爆棚了
            var PeakTaskLimit = common.GetDictValue("PeakTaskLimit");
            int PeakTaskThreshold = int.TryParse(PeakTaskLimit, out var PeakTaskLimitF) && PeakTaskLimitF > 0 ? PeakTaskLimitF : 10;



            // 资源紧张时单一层最大车辆数
            int MaxVehiclesPerLayerInScarce = MaxVehiclesPerLayerInScarceGG;



            // 系统参数
            double HighLoadThreshold = HighLoadThresholdG;         // 高负载阈值(任务数/空闲车辆数)
            double LowLoadThreshold = LowLoadThresholdG;          // 低负载阈值
            int MaxVehiclesPerLayer = MaxVehiclesPerLayerGG;            // 每层最大车辆数
            int CriticalTaskThreshold = CriticalTaskThresholdGG;          // 任务数临界值

            const int SingleTransferLimit = 1;             //单次目标曾只能1台车
            #endregion


            // 处理空闲车辆为0的极端情况 多增加了个思路

            // 存储每个楼层的【负载率】= 任务数 / 空闲车数
            var layerLoadRates = new Dictionary<int, double>();
           
            //1.遍历每个楼层
            foreach (var (layerKey, taskCount) in layerTasks)
            {
                bool ifLoade = true;

                #region  安全区域判断  当前层如果安全报警了就不能换层了
                string sArea = "19001";
                var v_MainList = await v_DeviceMainRepository.GetVDevices(sArea);
                if (v_MainList is { })
                {
                    var strAreaData = v_MainList.FirstOrDefault().Data;
                    int value = strAreaData.Value<int>($"layer{layerKey}");
                    if (value != 0)
                    {
                        ifLoade = false;
                        safetyLayers.Add(layerKey);
                    }
                }

                #endregion




                // 获取当前楼层的空闲车辆数量
                var idleCount = idleVehiclesByLayer.GetValueOrDefault(layerKey, new List<string>()).Count;

                // 空闲车辆为0但有任务时，负载率设为高值（优先处理）
                // 计算负载率（核心）
                // 1. 没空闲车 + 有任务 → 负载率设为 1000（极高优先级）
                // 2. 否则 → 任务数 / 空闲车数
                //var loadRate = idleCount == 0 ? (taskCount > 0 ? 1000 : 0) : (double)taskCount / idleCount;
                // totalVehiclesByLayer[i]
                var loadRate = 0.0;
                if (ifLoade)
                {
                    //var loadRate = idleCount == 0 ? (taskCount > allowLayerCount  ? 1000 : 0) : (double)taskCount / idleCount;
                     //loadRate = idleCount == 0 ? (taskCount > totalVehiclesByLayer[layerKey] ? (double)taskCount / idleCount + 1 : 0) : (double)taskCount / idleCount;
                     //loadRate = idleCount == 0 ? taskCount > totalVehiclesByLayer[layerKey] ? (double)taskCount / idleCount + 1 : 0 : (double)taskCount / idleCount;
                    if (idleCount == 0 && totalVehiclesByLayer[layerKey] < MaxVehiclesPerLayerInScarce)
                    {
                        loadRate =  taskCount > totalVehiclesByLayer[layerKey] ? (double)taskCount / idleCount + 1 : 0 ;
                    }
                    else
                    {
                        loadRate = (double)taskCount / idleCount;
                    }
                }
               

                // 把楼层和负载率存起来
                layerLoadRates[layerKey] = loadRate;
                logger.LogInformation(1,$"对应楼层:{layerKey}****换层负载值:{loadRate}****对应总车数****{totalVehiclesByLayer[layerKey]}****对应任务数****{taskCount}****空闲车idleCount****{idleCount}");
            }

            // 2.增加优先级排序，区分紧急程度
            //筛选【需要车的楼层】= 目标层
            var targetLayers = layerLoadRates
                .Where(lr =>
                    lr.Value > HighLoadThreshold ||              // 负载过高
                    layerTasks[lr.Key] > CriticalTaskThreshold   // 任务超临界值
                  )                                              // 任务数达上限CriticalTaskThreshold临界值 
                .OrderByDescending(lr =>
                {
                    var taskCount = layerTasks[lr.Key];
                    if (taskCount >= PeakTaskThreshold) return 3;       // 最高优先级：任务达上限 // 任务满了 → 最高优先级
                    if (taskCount > CriticalTaskThreshold) return 2;    // 中高优先级：超临界值 // 超临界 → 次高
                    return lr.Value > HighLoadThreshold ? 1 : 0;        // 基础优先级：高负载 // 高负载 → 普通
                })
                .ThenByDescending(lr => lr.Value)                   // 负载越高越排前面
                .ToList();

            //增加 强制保留车数的层  一般都是一层有空托盘回库  即便是没任务 也必须留下一台车  楼层信息
            //var reservedVehicleLayer = common.GetDictValue("reservedVehicleLayer");
            ////int reservedVehicleLayerG = int.TryParse(reservedVehicleLayer, out var reservedVehicleLayerF) && reservedVehicleLayerF > 0 ? reservedVehicleLayerF : 1;
            //string[] reservedVehicleLayerGStr = string.IsNullOrWhiteSpace(reservedVehicleLayer) ? Array.Empty<string>() : reservedVehicleLayer.Split(";", StringSplitOptions.RemoveEmptyEntries);

            //Update KUn 4.0
            var reservedVehicleLayer = common.GetDictValue("reservedVehicleLayer");
            HashSet<int> reservedVehicleLayers = new HashSet<int>();
            if (!string.IsNullOrWhiteSpace(reservedVehicleLayer))
            {
                var layers = reservedVehicleLayer.Split(new[] { ';'},StringSplitOptions.RemoveEmptyEntries);
                foreach (var layerStr in layers)
                {
                    if (int.TryParse(layerStr.Trim(),out int layer)&&layer >0)
                    {
                        reservedVehicleLayers.Add(layer);
                    }
                }
            }

            if (reservedVehicleLayers.Count ==0)
            {
                reservedVehicleLayers.Add(1);
            }







            //1层一直供空托 至少保留一台车 强制保留空车，即便当前层没任务  这车也得留下一台，因为出库 会有离散空托回库
            //var oneLayerCount = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(reservedVehicleLayerG);

            #region 注释
            // 源层筛选（确保迁出后自身负载安全）
            //var sourceLayers = layerLoadRates
            //    .Where(lr =>
            //        !targetLayers.Any(t => t.Key == lr.Key) && // 排除目标层
            //        layerTasks[lr.Key] <= 5 &&
            //        (lr.Value < LowLoadThreshold ||idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > MinVehiclesPerActiveLayer) &&
            //        // 确保迁出后源层仍有足够车辆（有任务层至少保留1台）
            //        (layerTasks[lr.Key] == 0 ||idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > MinVehiclesPerActiveLayer) &&
            //       // 新增：1层特殊限制 - 只有总车辆数>1时才能作为源层
            //        (lr.Key != 1 || oneLayerCount.Count() > 1)
            //    )
            //    .OrderBy(lr => lr.Value) // 负载率越低越优先迁出
            //    .ThenByDescending(lr => idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count) // 空闲多的优先
            //    .ToList();


            // 总车数考虑源层筛选（核心修改：非1层改为按总车数保留）
            //var sourceLayers = layerLoadRates
            //    .Where(lr =>
            //        !targetLayers.Any(t => t.Key == lr.Key) &&
            //        layerTasks[lr.Key] <= 5 &&
            //        // 【新修改】非1层取消“空闲车数量”限制，改为总车数校验
            //        (lr.Key == 1 || (lr.Value < LowLoadThreshold || totalVehiclesByLayer[lr.Key] > MinVehiclesPerActiveLayer)) &&
            //        // 【新修改】所有层统一按总车数保留：有任务层保留1台总车，无任务层可全部迁出
            //        (layerTasks[lr.Key] == 0 || totalVehiclesByLayer[lr.Key] > MinVehiclesPerActiveLayer) &&
            //        // 1层源层条件：总车数≥1
            //        (lr.Key != 1 || totalVehiclesByLayer[lr.Key] >1)

            //    )
            //    .OrderBy(lr => lr.Value)
            //    .ThenByDescending(lr => totalVehiclesByLayer[lr.Key]) // 【新修改】按总车数排序，总车多的优先迁出
            //    .ToList();


            ///只考虑空闲车
            //var sourceLayers = layerLoadRates
            //.Where(lr =>
            //    !targetLayers.Any(t => t.Key == lr.Key) &&
            //    layerTasks[lr.Key] <= 5 &&
            //     (lr.Value < LowLoadThreshold || idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > MinVehiclesPerActiveLayer) &&
            //   // 【新修改】所有层统一按总车数保留：有任务层保留1台总车，无任务层可全部迁出
            //    (layerTasks[lr.Key] == 0 || idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > MinVehiclesPerActiveLayer) &&
            //    // 1层源层条件：总车数≥1
            //    (lr.Key == 1 && totalVehiclesByLayer[lr.Key] > 1)

            //)
            //.OrderBy(lr => lr.Value)
            //.ThenByDescending(lr => idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count) 
            //.ToList();
            #endregion


            //起始层 源 强制回空托车数强制保留车数是1 程序写死了
            //var sourceLayers = layerLoadRates
            //    .Where(lr =>
            //   !targetLayers.Any(t => t.Key == lr.Key) && //这一层 不在目标层列表里（不能既是出车层，又是进车层）
            //   layerTasks[lr.Key] <= allowLayerCount && //允许换层任务数
            //                                            // 所有层统一按空车数保留：有任务层保留1台空车，无任务层可全部迁出 有摸鱼的不干活的 人均小于1 层负载低 或者 空车足够多 这一层的空车数量 > 最低保留空车数（车太多了，可以调走）
            //   (lr.Value < LowLoadThreshold || idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > MinVehiclesPerActiveLayer) &&
            //   //这一层 没任务  并且车数大于最小保留数量 
            //   (layerTasks[lr.Key] == 0 || idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > MinVehiclesPerActiveLayer) &&
            //   // 特殊层限制：必须保留至少1台空车，所以空车数必须大于1才能作为源层
            //   (lr.Key != reservedVehicleLayerG || idleVehiclesByLayer.GetValueOrDefault(reservedVehicleLayerG, new List<string>()).Count > 1)
            //    )
            //    .OrderBy(lr => lr.Value)
            //    .ThenByDescending(lr => idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count)
            //    .ToList();
            //起始层 源 强制回空托车数强制保留车数是1 程序写死了
            var sourceLayers = layerLoadRates
                .Where(lr =>!targetLayers.Any(t => t.Key == lr.Key)&& !safetyLayers.Contains(lr.Key) && //这一层 不在目标层列表里（不能既是出车层，又是进车层）
               layerTasks[lr.Key] <= allowLayerCount && //允许换层任务数
                                                        // 所有层统一按空车数保留：有任务层保留1台空车，无任务层可全部迁出 有摸鱼的不干活的 人均小于1 层负载低 或者 空车足够多 这一层的空车数量 > 最低保留空车数（车太多了，可以调走）
               (lr.Value < LowLoadThreshold || idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > MinVehiclesPerActiveLayer) &&
               //这一层 没任务  并且车数大于最小保留数量 
               (layerTasks[lr.Key] == 0 || idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > MinVehiclesPerActiveLayer) &&
               // 特殊层限制：必须保留至少1台空车，所以空车数必须大于1才能作为源层
               (  reservedVehicleLayers.Contains(lr.Key) || idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > 4)
                )
                .OrderBy(lr => lr.Value)
                .ThenByDescending(lr => idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count)
                .ToList();





            #region 防抖
            //var debounceMinutes = 3; // 持续3分钟才生效
            //var expireHours = 1;    // 1小时过期清理
            //var filePath = @"D:\siasun\WCS\debounce_scope_data.json";
            //var now = DateTime.Now;
            //var firstDetectTimes = new Dictionary<(int, string), DateTime>();
            //if (File.Exists(filePath))
            //{
            //    try
            //    {
            //        var json = await File.ReadAllTextAsync(filePath);
            //        //firstDetectTimes = JsonSerializer.Deserialize<Dictionary<(int, string), DateTime>>(json)
            //        //    ?? firstDetectTimes;

            //        using var memoryStream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            //        firstDetectTimes = await JsonSerializer.DeserializeAsync<Dictionary<(int, string), DateTime>>(memoryStream)
            //            ?? firstDetectTimes;



            //    }
            //    catch (Exception)
            //    {
            //        // 处理文件损坏等异常，使用空字典
            //        firstDetectTimes = new Dictionary<(int, string), DateTime>();
            //    }
            //}
            //else
            //{
            //    // 文件不存在时，创建空文件
            //    try
            //    {
            //        // 确保目录存在（如果文件路径包含子目录）
            //        var directory = Path.GetDirectoryName(filePath);
            //        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            //        {
            //            Directory.CreateDirectory(directory);
            //        }

            //        // 写入空字典的JSON（避免后续读取时解析空文件报错）
            //        var emptyJson = JsonSerializer.Serialize(firstDetectTimes);
            //        await File.WriteAllTextAsync(filePath, emptyJson);
            //    }
            //    catch (Exception ex)
            //    {
            //        // 处理创建文件失败的异常（如权限问题）
            //        Console.WriteLine($"创建文件失败: {ex.Message}");
            //        // 可根据业务需求决定是否抛出异常或继续执行
            //        // throw;
            //    }
            //}
            //// 2. 清理过期记录
            //var expiredKeys = firstDetectTimes
            //    .Where(kv => (now - kv.Value).TotalHours > expireHours)
            //    .Select(kv => kv.Key)
            //    .ToList();
            //foreach (var key in expiredKeys)
            //    firstDetectTimes.Remove(key);

            //// 3. 记录当前候选层的首次出现时间
            //foreach (var layer in targetLayers.Select(l => l.Key))
            //{
            //    var key = (layer, "Target");
            //    if (!firstDetectTimes.ContainsKey(key))
            //    {
            //        firstDetectTimes[key] = now;
            //    }
            //}
            //foreach (var layer in sourceLayers.Select(l => l.Key))
            //{
            //    var key = (layer, "Source");
            //    if (!firstDetectTimes.ContainsKey(key))
            //    {
            //        firstDetectTimes[key] = now;
            //    }
            //}
            //// 4. 筛选出持续3分钟以上的有效层（核心防抖）
            //var validTargets = targetLayers
            //    .Where(l => firstDetectTimes.TryGetValue((l.Key, "Target"), out var firstTime)
            //        && (now - firstTime).TotalMinutes >= debounceMinutes)
            //    .ToList();

            //var validSources = sourceLayers
            //    .Where(l => firstDetectTimes.TryGetValue((l.Key, "Source"), out var firstTime)
            //        && (now - firstTime).TotalMinutes >= debounceMinutes)
            //    .ToList();
            //// 5. 用有效层替换原有列表（保持原有排序）
            //targetLayers = validTargets;
            //sourceLayers = validSources;

            //// 6. 保存记录到文件
            ////try
            ////{
            ////    var json = JsonSerializer.Serialize(firstDetectTimes);
            ////    File.WriteAllText(filePath, json);
            ////}
            ////catch (Exception ex)
            ////{
            ////    logger.LogInformation(1, "AutoChangeLayerTaskCommandHandler****防抖机制触发异常****"+ex.Message);
            ////}

            //// 6. 异步写入文件
            //try
            //{
            //    // 异步序列化字典为JSON
            //    using var serializeStream = new MemoryStream();
            //    await JsonSerializer.SerializeAsync(serializeStream, firstDetectTimes);
            //    serializeStream.Position = 0; // 重置流位置，准备读取

            //    // 读取序列化后的JSON字符串
            //    using var streamReader = new StreamReader(serializeStream);
            //    var json = await streamReader.ReadToEndAsync();

            //    // 异步写入文件，不阻塞线程
            //    await File.WriteAllTextAsync(filePath, json);
            //}
            //catch (Exception ex)
            //{
            //    logger.LogInformation(1, "AutoChangeLayerTaskCommandHandler****防抖机制触发异常****" + ex.Message);
            //}



            var debounceMinutes = 3; // 持续3分钟才生效
            var expireHours = 1;    // 1小时过期清理
            var filePath = @"D:\siasun\WCS\debounce_scope_data.json";
            var now = DateTime.Now;

            // 【修改1：将字典键从ValueTuple改为字符串】
            var firstDetectTimes = new Dictionary<string, DateTime>();

            if (File.Exists(filePath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(filePath);
                    using var memoryStream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                    // 【修改2：反序列化为字符串键字典】
                    firstDetectTimes = await JsonSerializer.DeserializeAsync<Dictionary<string, DateTime>>(memoryStream)
                        ?? firstDetectTimes;
                }
                catch (Exception)
                {
                    // 处理文件损坏等异常，使用空字典
                    firstDetectTimes = new Dictionary<string, DateTime>();
                }
            }
            else
            {
                // 文件不存在时，创建空文件
                try
                {
                    var directory = Path.GetDirectoryName(filePath);
                    if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    // 【修改3：序列化空的字符串键字典】
                    var emptyJson = JsonSerializer.Serialize(firstDetectTimes);
                    await File.WriteAllTextAsync(filePath, emptyJson);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"创建文件失败: {ex.Message}");
                }
            }

            // 2. 清理过期记录（逻辑不变）
            var expiredKeys = firstDetectTimes
                .Where(kv => (now - kv.Value).TotalHours > expireHours)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in expiredKeys)
                firstDetectTimes.Remove(key);

            // 3. 记录当前候选层的首次出现时间
            // 【修改4：将元组键转换为字符串键（用|分隔）】
            foreach (var layer in targetLayers.Select(l => l.Key))
            {
                var key = $"{layer}|Target"; // 例如："5|Target"
                if (!firstDetectTimes.ContainsKey(key))
                {
                    firstDetectTimes[key] = now;
                }
            }
            foreach (var layer in sourceLayers.Select(l => l.Key))
            {
                var key = $"{layer}|Source"; // 例如："3|Source"
                if (!firstDetectTimes.ContainsKey(key))
                {
                    firstDetectTimes[key] = now;
                }
            }

            // 4. 筛选出持续3分钟以上的有效层（核心防抖）
            // 【修改5：使用字符串键判断】
            var validTargets = targetLayers
                .Where(l => firstDetectTimes.TryGetValue($"{l.Key}|Target", out var firstTime)
                    && (now - firstTime).TotalMinutes >= debounceMinutes)
                .ToList();

            var validSources = sourceLayers
                .Where(l => firstDetectTimes.TryGetValue($"{l.Key}|Source", out var firstTime)
                    && (now - firstTime).TotalMinutes >= debounceMinutes)
                .ToList();

            // 5. 用有效层替换原有列表（保持原有排序）
            targetLayers = validTargets;
            sourceLayers = validSources;

            // 6. 异步写入文件（无需转换器，直接序列化）
            try
            {
                using var serializeStream = new MemoryStream();
                // 【修改6：直接序列化字符串键字典】
                await JsonSerializer.SerializeAsync(serializeStream, firstDetectTimes);
                serializeStream.Position = 0;

                using var streamReader = new StreamReader(serializeStream);
                var json = await streamReader.ReadToEndAsync();
                await File.WriteAllTextAsync(filePath, json);
            }
            catch (Exception ex)
            {
                logger.LogInformation(1, "AutoChangeLayerTaskCommandHandler****防抖机制触发异常****" + ex.Message);
            }
            #endregion



            // 生成换层计划（增加资源约束校验）
            var changePlans = new List<(string VehicleId, int FromLayer, int ToLayer)>();

            // 统计当前各层总车辆数（空闲+处理任务中）
            //var totalVehiclesByLayer = new Dictionary<int, int>();
            //for (int i = 1; i <= 4; i++)
            //{
            //    totalVehiclesByLayer[i] = (await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(i)).Count();
            //}


            //0车层
            var zeroVehicleLayers = Enumerable.Range(1, intLayer)
            .Where(layer => totalVehiclesByLayer[layer] == 0)
            .ToList();
            //优先让没车的先有车  小康生活  
            //0层换层方法
            foreach (var zeroLayer in zeroVehicleLayers)
            {
                // 找到车辆最多的层（排除1层或确保1层有足够车辆可迁出）
                //var candidateSourceLayers = totalVehiclesByLayer
                //    .Where(l => l.Key != zeroLayer) // 排除目标层自身
                //    .OrderByDescending(l => l.Value) // 按车辆数降序排列
                //    .ToList();

                //var candidateSourceLayers = totalVehiclesByLayer
                //     .Where(l => l.Key != zeroLayer) // 排除目标层自身
                //     // 第一排序：按 层负载率 从小到大
                //     .OrderBy(l => layerLoadRates[l.Key])
                //     // 第二排序：按 空车数 从大到小
                //     .ThenByDescending(l => idleVehiclesByLayer.GetValueOrDefault(l.Key, new List<string>()).Count)
                //     .ToList();

                //判断当前层有没有入库任务 有入库任务 强行叫鸡

                var Intask = await rMSTaskRepository.GetAllIntTasK(zeroLayer);

                if (Intask != null && Intask.Count() > 0)
                {

                    //有缘叫车  和强制叫车
                    if (sourceLayers.Any())
                    {
                        // 寻找最合适的源层（优先选择车辆最多且可以迁出的层）
                        foreach (var source in sourceLayers)
                        {
                            var sourceLayer = source.Key;
                            var sourceVehicleCount = source.Value;

                            // 检查源层是否可以迁出车辆（特定楼层强制保留保留1台）
                            //if (sourceLayer == reservedVehicleLayerG && sourceVehicleCount <= 1)
                            //    continue;
                            if (!reservedVehicleLayers.Contains(sourceLayer) && sourceVehicleCount <= 1)
                                continue;

                            // 非1层至少保留 MinVehiclesPerActiveLayer 台  数据库中配置的
                            //if (sourceLayer != reservedVehicleLayerG && sourceVehicleCount <= MinVehiclesPerActiveLayer)
                            //    continue;
                            //
                            //
                            if (!reservedVehicleLayers.Contains(sourceLayer) && sourceVehicleCount <= MinVehiclesPerActiveLayer)
                                continue;


                            // 检查该层是否有空闲车辆可迁出
                            var sourceIdleVehicles = idleVehiclesByLayer.GetValueOrDefault(sourceLayer, new List<string>());
                            if (sourceIdleVehicles.Count == 0)
                                continue;

                            //当前车数已经达标小康
                            bool isZeroLayerOverMax = totalVehiclesByLayer[zeroLayer] >= MaxVehiclesPerLayerInScarce;
                            if (isZeroLayerOverMax)
                                break; // 已达上限，停止迁入

                            // 从该层选择1台空闲车辆
                            var availableVehicles = (await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(sourceLayer))
                                .Where(v => v.connected == 1 && v.rms_status != 30 && v.hand_status == 1 && v.batteing == 0 && v.battey > 30 )
                                .Select(v => v.rms_id.ToString())
                                .Intersect(sourceIdleVehicles) // 确保是空闲车
                                .Take(1)
                                .ToList();


                            if (availableVehicles.Any())
                            {

                                changePlans.Add((
                                    VehicleId: availableVehicles.First(),
                                    FromLayer: sourceLayer,
                                    ToLayer: zeroLayer
                                ));

                                // 更新车辆计数
                                totalVehiclesByLayer[sourceLayer]--;
                                totalVehiclesByLayer[zeroLayer]++;

                                logger.LogInformation($"AutoChangeLayerTaskCommandHandler****目标层{zeroLayer}无车辆，从{sourceLayer}层调配车辆{availableVehicles.First()}");
                                break; // 只调配1台车
                            }
                        }
                    }
                    else
                    {
                        //强制叫车  从车多的层强制要一个  增加关联锁的逻辑
                        //当前层有车了就不能在强制叫了啊，叫一个得了
                        var candidateSourceLayers = totalVehiclesByLayer
                             .Where(l => l.Key != zeroLayer) // 排除目标层自身
                             .OrderBy(l => layerLoadRates[l.Key])// 第一排序：按 层负载率 从小到大
                                                                 //.ThenByDescending(l => idleVehiclesByLayer.GetValueOrDefault(l.Key, new List<string>()).Count) // 第二排序：按 空车数 从大到小
                             .ThenByDescending(l => l.Value)
                             .ToList();
                        foreach (var source in candidateSourceLayers)
                        {
                            var sourceLayer = source.Key;
                            var sourceVehicleCount = source.Value;

                            // 检查源层是否可以迁出车辆（特定楼层强制保留保留1台）
                            if (!reservedVehicleLayers.Contains(sourceLayer) && sourceVehicleCount <= 4)
                                continue;

                            // 非1层至少保留 MinVehiclesPerActiveLayer 台  数据库中配置的
                            if (!reservedVehicleLayers.Contains(sourceLayer) && sourceVehicleCount <= MinVehiclesPerActiveLayer)
                                continue;

                            //// 检查该层是否有空闲车辆可迁出
                            //var sourceIdleVehicles = idleVehiclesByLayer.GetValueOrDefault(sourceLayer, new List<string>());
                            //if (sourceIdleVehicles.Count == 0)
                            //    continue;

                            //当前车数已经达标小康
                            bool isZeroLayerOverMax = totalVehiclesByLayer[zeroLayer] >= MaxVehiclesPerLayerInScarce;
                            if (isZeroLayerOverMax)
                                break; // 已达上限，停止迁入

                            // 从该层选择1台空闲车辆
                            var availableVehicles = (await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(sourceLayer))
                                .Where(v => v.connected == 1 && v.rms_status != 30 && v.hand_status == 1 && v.batteing == 0 && v.battey > 30)
                                .Select(v => v.rms_id.ToString())
                                /*  .Intersect(sourceIdleVehicles)*/ // 确保是空闲车
                                .Take(1)
                                .ToList();
                            //当前车没被锁定 T_FORCECHANGELAYER  判断这个表当前车字段被锁定 没  没被锁定的可以选  增加数据库表
                            if (availableVehicles.Any())
                            {
                                var singleVehcileLocked = await rmsChangeLayer.selectSingleChangerLayerLocked(Convert.ToInt32(availableVehicles.First()));
                                if (singleVehcileLocked != null && singleVehcileLocked.ChangeLayerLocked ==1)
                                {
                                    continue;
                                }
                            }

                            if (availableVehicles.Any())
                            {

                                changePlans.Add((
                                    VehicleId: availableVehicles.First(),
                                    FromLayer: sourceLayer,
                                    ToLayer: zeroLayer
                                ));

                                // 更新车辆计数
                                totalVehiclesByLayer[sourceLayer]--;
                                totalVehiclesByLayer[zeroLayer]++;

                                logger.LogInformation($"AutoChangeLayerTaskCommandHandler****目标层{zeroLayer}无车辆，从{sourceLayer}层调配车辆{availableVehicles.First()}");
                                break; // 只调配1台车
                            }
                        }


                    }

                }
            }



            foreach (var target in targetLayers)
            {
                //0层的不在这里进行换层
                if (zeroVehicleLayers.Contains(target.Key))
                {
                    continue;
                }

                var targetLayer = target.Key;

                // 如果该目标层已经通过上面的逻辑分配了车辆，则跳过
                if (zeroVehicleLayers.Contains(targetLayer) && totalVehiclesByLayer[targetLayer] > 0)
                {
                    continue;
                }

                var currentTargetVehicles = totalVehiclesByLayer[targetLayer];





                // 目标层可接受的最大迁入车辆（不超过层上限和全局资源）
                //var maxAcceptable = Math.Min(
                //    MaxVehiclesPerLayer - currentTargetVehicles,
                //    TotalVehicles - totalVehiclesByLayer.Values.Sum() + currentTargetVehicles // 全局剩余可分配量
                //);
                //maxAcceptable = Math.Min(maxAcceptable, MaxVehiclesPerLayerInScarce - currentTargetVehicles); // 资源紧张时上限

                //考虑以后下线的车  有单独维修层 目前都是1层  暂时用不到
                int globalRemaining = TotalVehicles - totalVehiclesByLayer.Values.Sum();
                globalRemaining = Math.Max(globalRemaining, 0);

                // 即使globalRemaining=0，只要源层有可迁出车辆、目标层有空间，仍可调车
                // 判断目标层是否处于【资源紧张】状态
                // 满足任一条件就算紧张：
                // 1. 目标层当前车辆 > 高负载阈值
                // 2. 目标层任务数 >  峰值
                // 3. 目标层任务数 ≥ 临界任务阈值
                //bool isResourceScarce = target.Value > HighLoadThreshold || layerTasks[targetLayer] > CriticalTaskThreshold || layerTasks[targetLayer] >= 10;
                bool isResourceScarce = target.Value > HighLoadThreshold || layerTasks[targetLayer] >= PeakTaskThreshold || layerTasks[targetLayer] > CriticalTaskThreshold;
                int currentLayerMax = isResourceScarce ?  MaxVehiclesPerLayer : MaxVehiclesPerLayerInScarce;
                int maxAcceptableByLayer = currentLayerMax - currentTargetVehicles;


                // 目标层最大可接受量 = 层容量 - 已有车辆
                // 保证不会出现负数，最少是0
                int maxAcceptable = Math.Max(maxAcceptableByLayer, 0);

                #region  注释
                ////int globalRemaining = TotalVehicles - totalVehiclesByLayer.Values.Sum(); // 正确：总车数 - 各层已分配总和 = 全局可调配余量
                //int globalRemaining = TotalVehicles - currentTargetVehicles; // 正确：总车数 - 各层已分配总和 = 全局可调配余量
                //globalRemaining = Math.Max(globalRemaining, 0); // 避免负数（比如各层总和算错时）


                //// 先判断是否为“资源紧张场景”（目标层符合高负载/超临界任务/任务达10，即targetLayers筛选条件）
                //bool isResourceScarce = target.Value > HighLoadThreshold || layerTasks[targetLayer] > CriticalTaskThreshold || layerTasks[targetLayer] >= 10;
                //// 选择当前层的实际最大上限
                //int currentLayerMax = isResourceScarce ? MaxVehiclesPerLayerInScarce : MaxVehiclesPerLayer;
                //// 计算目标层可接受的最大迁入量（不超过层上限、不超过全局余量）
                //int maxAcceptableByLayer = currentLayerMax - currentTargetVehicles; // 层上限允许的最大迁入数
                //int maxAcceptable = Math.Min(maxAcceptableByLayer, globalRemaining); // 取层上限和全局余量的最小值
                //maxAcceptable = Math.Max(maxAcceptable, 0); // 确保不小于0（避免负数迁入）

                #endregion


                if (maxAcceptable <= 0) continue;


                // 计算实际需要的车辆数（基于任务缺口）
                int neededVehicles =0;

                #region  注释
                //if (layerTasks[targetLayer] >= PeakTaskThreshold)
                //{
                //    //neededVehicles = maxAcceptable; // 任务达上限时按最大可接受量迁入
                //    neededVehicles = Math.Min(maxAcceptable, SingleTransferLimit);
                //}
                //else if (layerTasks[targetLayer] > CriticalTaskThreshold)
                //{
                //    //neededVehicles = Math.Min(maxAcceptable, layerTasks[targetLayer] - currentTargetVehicles);
                //    //neededVehicles = Math.Min(Math.Min(maxAcceptable, layerTasks[targetLayer] - currentTargetVehicles), SingleTransferLimit);  // 【修改2：限制需车数≤1】
                //    neededVehicles = Math.Min(Math.Min(MaxVehiclesPerLayerInScarce, layerTasks[targetLayer] - currentTargetVehicles), SingleTransferLimit);  // 【修改2：限制需车数≤1】
                //}
                //else
                //{
                //    //neededVehicles = Math.Min(maxAcceptable, (int)Math.Ceiling(layerTasks[targetLayer] / HighLoadThreshold) - currentTargetVehicles);
                //    neededVehicles = Math.Min(Math.Min(maxAcceptable, (int)Math.Ceiling(layerTasks[targetLayer] / HighLoadThreshold) - currentTargetVehicles), SingleTransferLimit);  
                //}
                #endregion

                if (layerTasks[targetLayer] >= PeakTaskThreshold && currentTargetVehicles < MaxVehiclesPerLayer && maxAcceptable > 0)
                {
                    neededVehicles = Math.Min(maxAcceptable, SingleTransferLimit);
                }
                else if (layerTasks[targetLayer] > CriticalTaskThreshold && currentTargetVehicles < MaxVehiclesPerLayerInScarce && maxAcceptable > 0)
                {
                    neededVehicles = Math.Min(maxAcceptable, SingleTransferLimit);
                }
                else if (maxAcceptable > 0 && currentTargetVehicles < MaxVehiclesPerLayer)
                {
                    var needVehicle = (int)Math.Ceiling(layerTasks[targetLayer] / HighLoadThreshold) - currentTargetVehicles;
                    if (needVehicle > currentTargetVehicles)
                    {
                        neededVehicles = Math.Min(Math.Min(maxAcceptable, needVehicle), SingleTransferLimit);
                    }
                }
               



                    // 二次校验neededVehicles（确保不超层上限和全局余量，避免逻辑漏洞
                //neededVehicles = Math.Min(neededVehicles, maxAcceptableByLayer); // 不超当前层上限
                neededVehicles = Math.Min(neededVehicles, maxAcceptable); // 不超当前层上限
                //neededVehicles = Math.Min(neededVehicles+ currentTargetVehicles, MaxVehiclesPerLayerInScarce);     // 不超全局余量
                neededVehicles = Math.Min(neededVehicles+ currentTargetVehicles, MaxVehiclesPerLayer);     // 不超全局余量
                neededVehicles = Math.Max(neededVehicles, 0);                  // 避免负数
                if (neededVehicles <= 0) continue;

                //neededVehicles = Math.Max(neededVehicles, 0);
                //if (neededVehicles <= 0) continue;

                // 从源层迁移车辆
                foreach (var source in sourceLayers.ToList()) // ToList避免迭代中修改集合
                {
                    var sourceLayer = source.Key;

                    // 【新修改】所有层统一按总车数计算可迁出量
                    //var minReserve = layerTasks[sourceLayer] > 0 ? MinVehiclesPerActiveLayer : 0;


                    var sourceIdleVehicles = idleVehiclesByLayer.GetValueOrDefault(sourceLayer, new List<string>());

                    //有任务必须保留的车数   没任务就倾其所有喽
                    var minReserve = layerTasks[sourceLayer] > 0 ? MinVehiclesPerActiveLayer : 0;


                    currentTargetVehicles = totalVehiclesByLayer[targetLayer]; // 实时更新当前车辆数
                    //再次校验下 当前层车数是不是都够了
                    maxAcceptableByLayer = currentLayerMax - currentTargetVehicles;
                    maxAcceptable = Math.Max(maxAcceptableByLayer, 0);
                    if (maxAcceptable <= 0)
                        break;  // 目标层已达上限，停止接收

                    //if (sourceLayer == reservedVehicleLayerG)
                    //{
                    //    minReserve = Math.Max(minReserve, 1);
                    //}

                    // 新增：1层强制最少保留1台，无论是否有任务  1楼需要空托入  空托出
                    //minReserve = Math.Max(minReserve, sourceLayer == reservedVehicleLayerG ? 1 : 0);
                    minReserve = Math.Max(minReserve,  reservedVehicleLayers.Contains(sourceLayer) ? 4 : 0);



                    #region 注释
                    //只有空闲车才能去
                    //var transferable = Math.Min(neededVehicles, sourceIdleVehicles.Count - minReserve);

                    //确保1层至少有1台车
                    //if (sourceLayer == 1)
                    //{
                    //    transferable = Math.Min(transferable, totalVehiclesByLayer[sourceLayer] - 1);
                    //}
                    //else
                    //{
                    //    transferable = Math.Min(transferable, totalVehiclesByLayer[sourceLayer] - minReserve); // 非1层按规则保留
                    //}
                    #endregion

                    //用所有车计算可迁出的
                    //var transferable = Math.Min(neededVehicles, totalVehiclesByLayer[sourceLayer] - minReserve);

                    //if (sourceLayer == reservedVehicleLayerG)
                    //{
                    //    transferable = Math.Min(Math.Min(transferable, totalVehiclesByLayer[sourceLayer] - 1), SingleTransferLimit);
                    //}
                    //else
                    //{
                    //    transferable = Math.Min(Math.Min(transferable, totalVehiclesByLayer[sourceLayer] - minReserve), SingleTransferLimit);
                    //}

                    //可以迁出的车辆数量
                    //int transferable = Math.Min(
                    //    Math.Min(neededVehicles, totalVehiclesByLayer[sourceLayer] - minReserve),
                    //    Math.Min(totalVehiclesByLayer[sourceLayer] - (sourceLayer == reservedVehicleLayerG ? 1 : minReserve), SingleTransferLimit)
                    //   );

                    //Update KUn 4.0 换层更新
                    int baseReserve = reservedVehicleLayers.Contains(sourceLayer) ? 4 : minReserve;
                    int transferable = Math.Min(
                        Math.Min(neededVehicles, totalVehiclesByLayer[sourceLayer] - baseReserve),
                       SingleTransferLimit
                       );



                    if (transferable <= 0) continue;

                    //// 当前层所有车  
                    //var allValidVehicles = (await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(sourceLayer))
                    //    .Where(v => v.connected == 1 && v.rms_status!= 30 &&v.hand_status ==1 && v.batteing == 0) // 仅筛选状态正常的
                    //    .Select(v => v.rms_id.ToString())
                    //    .Take(transferable)
                    //    .ToList();


                    // 当前层所有状态正常的车（仅选1台）
                    var allValidVehicles = (await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(sourceLayer))
                        .Where(v => v.connected == 1 && v.rms_status != 30 && v.hand_status == 1 && v.batteing == 0 && v.battey > 30) // 仅筛选状态正常的
                        .Select(v => v.rms_id.ToString())
                        .Take(Math.Min(transferable, SingleTransferLimit))
                        .ToList();


                    #region  注释
                    // 选择迁移车辆
                    //var selectedVehicles = sourceIdleVehicles.Take(transferable).ToList();
                    //changePlans.AddRange(selectedVehicles.Select(v =>
                    //    (VehicleId: v, FromLayer: sourceLayer, ToLayer: targetLayer)));

                    //// 更新状态（模拟迁移后的数据变化）
                    //neededVehicles -= transferable;
                    //totalVehiclesByLayer[sourceLayer] -= transferable;
                    //totalVehiclesByLayer[targetLayer] += transferable;
                    //sourceLayers.Remove(source); // 源层资源减少，重新排序

                    //if (neededVehicles == 0) break;
                    #endregion

                    if (allValidVehicles.Any())
                    {
                        changePlans.AddRange(allValidVehicles.Select(v =>
                          (VehicleId: v, FromLayer: sourceLayer, ToLayer: targetLayer)));

                        // 更新状态
                        neededVehicles -= transferable;
                        totalVehiclesByLayer[sourceLayer] -= transferable;
                        totalVehiclesByLayer[targetLayer] += transferable;
                        sourceLayers.Remove(source);

                        break;
                        //if (neededVehicles == 0) break;
                    }
                }
            }





            #region  注释
            //// 计算各层负载率（任务数/无任务的空闲车辆数）
            //var layerLoadRates = layerTasks.ToDictionary(
            //    t => t.Key,
            //    t => t.Value / Math.Max(1, idleVehiclesByLayer.GetValueOrDefault(t.Key, new List<string>()).Count));

            //// 找出需要迁入车辆的层（高负载层或任务数超多的层）
            //var targetLayers = layerLoadRates
            //    .Where(lr => lr.Value > HighLoadThreshold || layerTasks[lr.Key] > CriticalTaskThreshold)
            //    .OrderByDescending(lr => lr.Value)
            //    .ToList();

            //// 找出可以迁出车辆的层（低负载层或有空闲车的层）
            //var sourceLayers = layerLoadRates
            //    .Where(lr => lr.Value < LowLoadThreshold ||
            //               (!targetLayers.Any(t => t.Key == lr.Key) &&
            //                idleVehiclesByLayer.GetValueOrDefault(lr.Key, new List<string>()).Count > 0))
            //    .OrderBy(lr => lr.Value)
            //    .ToList();

            //// 生成换层计划
            //var changePlans = new List<(string VehicleId, int FromLayer, int ToLayer)>();

            //foreach (var target in targetLayers)
            //{
            //    // 计算目标层当前车辆数和可容纳的最大车辆数
            //    int currentVehicles = idleVehiclesByLayer.GetValueOrDefault(target.Key, new List<string>()).Count;
            //    int maxAcceptableVehicles = Math.Max(0, MaxVehiclesPerLayer - currentVehicles);

            //    if (maxAcceptableVehicles <= 0) continue;

            //    // 计算需要的车辆数
            //    int neededVehicles = layerTasks[target.Key] > CriticalTaskThreshold
            //        ? maxAcceptableVehicles // 任务数超多时直接按上限调度
            //        : Math.Min(maxAcceptableVehicles,
            //            (int)Math.Ceiling(layerTasks[target.Key] / 1.0) - currentVehicles);

            //    if (neededVehicles <= 0) continue;

            //    foreach (var source in sourceLayers)
            //    {
            //        // 获取源层无任务的空闲车辆
            //        var availableVehicles = idleVehiclesByLayer.GetValueOrDefault(source.Key, new List<string>());

            //        // 计算可调度的车辆数（保留至少1辆）
            //        int transferableCount = Math.Min(neededVehicles, availableVehicles.Count -
            //            (targetLayers.Any(t => t.Key == source.Key) ? 0 : 1)); // 目标层不自留车辆

            //        if (transferableCount <= 0) continue;

            //        // 选择要转移的车辆（确保是无任务的）
            //        var selectedVehicles = availableVehicles.Take(transferableCount).ToList();

            //        changePlans.AddRange(selectedVehicles.Select(v =>
            //            (VehicleId: v, FromLayer: source.Key, ToLayer: target.Key)));

            //        neededVehicles -= transferableCount;
            //        if (neededVehicles == 0) break;
            //    }
            //}
            #endregion


            // 执行换层计划（双重验证车辆状态）  就是要他妈在检查下当前这个傻鸟是不是正常的车  不是就不管了
            //车号   起始层  目标层    1.车起点是当前车位置   2.目标层取提升机出口输送机
            foreach (var (vehicleId, fromLayer, toLayer) in changePlans)
            {

                var vehicleinfo = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(vehicleId));
                string strStartCell = vehicleinfo.current_cell;
                string strEndCell = $"{toLayer:D2}-04-18";
                //在判断下当前车有没有任务
                var RmstaskCount = await rMSTaskRepository.GetCurrentVehicleTask(Convert.ToInt32(vehicleId));
                //查下IO_control没换层任务
                var IOControlMessage = await interfaceService.SyncOutput("WMS", "ChangeLayer", null, null, vehicleId);

                if (RmstaskCount.Count() == 0 && (IOControlMessage == null || Convert.ToInt32(IOControlMessage) == 0))
                {


                    logger.LogInformation(1, "AutoChangeLayerTaskCommandHandler****增加换层任务开始****车号:" + vehicleId + "起始层：" + fromLayer + "终止层:" + toLayer);

                    string SeDevice = $"{180}{fromLayer}";
                    string EnDevice = $"{180}{toLayer}";
                    var bean = new RMSTasks
                    {
                        Task_no = await common.GetRmsTaskNo(serviceProvider),
                        Relative_task_no = -1,
                        Start_Device = Convert.ToInt32(SeDevice),
                        End_Device = Convert.ToInt32(EnDevice),
                        Start_cell = strStartCell,
                        Current_Cell = "0",
                        End_Cell = strEndCell,
                        Rms_Id = Convert.ToInt32(vehicleId),
                        Rms_no = Convert.ToInt32(vehicleId),
                        pallet_barcode = vehicleId,
                        status = 1,
                        origin_pallet_barcode = "-",
                        deal_flag = 0,
                        task_level = 0,
                        remark = "自动换层任务",
                        task_kind = 5,
                        br_back = 0,
                        create_time = DateTime.Now,
                        Start_Z = fromLayer,
                        End_Z = toLayer,
                        Error_SplitStatus = 0
                    };
                    await autoBettey.CreateCrossBetteyTaskAsync(bean);
                    //Update KUn 3.0 增加车锁
                     await  rmsChangeLayer.UpdateVehicleLocked(Convert.ToInt32(vehicleId),1,0);
                    logger.LogInformation(1, "AutoChangeLayerTaskCommandHandler****增加换层****车号:" + vehicleId + "起始层：" + fromLayer + "终止层:" + toLayer);
                }

            }


        }
    }
}
