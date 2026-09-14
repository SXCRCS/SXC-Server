using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Asn1.Crmf;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Azure.Core.HttpHeader;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// Update KUn 3.0
    /// 充电逻辑
    /// 简化充电逻辑   保证尽量充满  
    /// 这是磷酸铁锂 需充满电
    /// </summary>
    public class AutoBettey
        (
        IServiceProvider serviceProvider,
        CommonOption com,
        ILogger<AutoBettey> _logger,
        IInterfaceService interfaceService,
        IRMSTaskRepository rMSTaskRepository,
        BiRang biRang,
        IRmsvehiclesRepository rmsvehiclesRepository,
        IWcsDevieRepository wcsDevieRepository,
        ICellCommonRepository cellCommonRepository,
        ISocketConnection socketConnection
        )
    {

        // rmsSelcect 用来保证一个车不会被多个任务同时选择
        public static object rmsSelcectLock = new();



        /// <summary>
        /// 返回当前位置是不是充电位置
        /// </summary>
        /// <param name="CellCode"></param>
        /// <returns></returns>
        public bool CellIsBatteyLocat(string CellCode)
        {
            var stationStr = com.GetDictValue("AllChargingPositions")?? "none";
            //if (CellCode == com.oneLayer_FirstBatteyLocat || CellCode == com.twoLayer_FirstBatteyLocat || CellCode == com.threeLayer_FirstBatteyLocat || CellCode == com.fourLayer_FirstBatteyLocat)
            if (stationStr.Contains(CellCode))
            {
                return true;
            }
            else
            {
                return false;
            }
        }
        //线程锁
        public object autoChargingAvoidance = new();
        /// <summary>
        /// 充电避让Kevin
        /// 充电避让任务插入  生成充电到当前位置任务时候 另一台车肯定是电量满足条件的 在充电位置的车全靠撵走   生成充电任务的时候 先给对应充电位置的车发充电结束 充电任务到终点 发充电开始
        /// </summary>
        /// <param name="CellCode"></param>
        /// <returns></returns>
        public async Task<bool> AutomaticChargingAvoidanceAsync(Rms_vehicles veh,int intZ)
        {

            if (await biRang.RmsHaveBRTask(veh.rms_name) == false)
            {
                //var layerTotal = com.GetDictValue("货位层数") is string value && int.TryParse(value, out var result) ? result : 0;
                //int device = intZ is >= 1 and <= layerTotal ? 1800 + intZ : 0;

                var layerTotal = int.TryParse(com.GetDictValue("货位层数"), out var total) ? total : 0;
                int device = 0;

                if (intZ >= 1 && intZ <= layerTotal)
                {
                    device = 1800 + intZ;
                }
                var cellTemp = com.GetDictValue("紧急货位");

                // 注意：这个写法同样要求 layerTotal 是常量，不推荐

                //D2 是格式化2位  不足补零
                //string cell = intZ is >= 1 and <= 4 ? $"{intZ:D2}-03-20" : "";
                string cell = intZ is >= 1 and <= 4 ? $"{intZ:D2}-{cellTemp}" : "";

                var entity = new RMSTasks
                {
                    Task_no =await com.GetRmsTaskNo(serviceProvider),
                    Relative_task_no = -1,
                    Start_Device = device,
                    End_Device = device,
                    Start_cell = cell,
                    End_Cell = cell,
                    Current_Cell ="0",
                    Rms_Id = veh.rms_id,
                    Rms_no = Convert.ToInt32(veh.rms_name),
                    pallet_barcode = veh.rms_name,
                    status = 1, //已经选完车了
                    origin_pallet_barcode ="", //已经选完车了
                    deal_flag = 0,
                    task_level = 0,
                    remark = "充电避让任务",
                    task_kind = 100,
                    create_time=DateTime.Now,
                    Start_Z = intZ,
                    End_Z = intZ,
                    Error_SplitStatus = 0
                };

                var result = await rMSTaskRepository.RMSInsertNewTask(entity);
                if (result)
                {
                    string Message = veh.rms_name + "完成当前送货任务，所在位置属于特殊位置，生成避让任务。避让终点为：" + cell;
                    _logger.LogInformation(1,"AutomaticChargingAvoidance****充电避让任务*****" + Message );
                    return true;
                }
                else
                {
                    string Message = veh.rms_name + "无法避让,且在充电位，强制生成前往**"+ cell + "**的避让任务。";
                    _logger.LogInformation(1,"AutomaticChargingAvoidance****"+ Message);
                    return false;
                }
            }

            return false;

        }


        /// <summary>
        /// 1.1循环遍历 对应的充电位置    找到一个充电位置后
        /// A.当前充电位置没车      1.优先找当前层所有的车   1.2.判断当前层车低于   不分配任务的电量  车  选第一个先去充电，
        ///                           没有   不分配任务的电量  车  选电量低于 75  空闲的车去充电   ， 电量不满足的 选空闲电量最低的去充电
        ///                         2.当前层没车，找除了当前层其他层  低于  不分配任务的电量 的车   去充电 跨层充电
        /// 
        /// B.当前充电位置有车， 1.当前车电量大于60，找当前层  是  不分配任务的电量  的车去充电    结束掉当前充电任务并且  A.生成2 条任务   一个是任务类型90的当前车的充电结束，  
        /// 另一个是  另一台车到当前充电位置充电任务（到达充电位置任务完成时候 生成冲点命令 ，单独写一个充电的发送）
        ///     2.车电量大于90的，找出空闲车中电量低于70的进行充电 电量最低的进行充电
        /// 充电开始 结束的命令  任务类型写成  98- 结束充电命令， 99充电任务 97 - 开始充电 命令
        /// Update KUn 3.0升级后的多车充电逻辑
        /// </summary>
        public async Task FindIdlecCharging()
        {
            //有换层任务进行的时候不执行充电方法
           


            var notWorkingBatteySetting = com.GetDictValue("不分配任务的电量");
            int notWorkingBattey = 30;
            if (int.TryParse(notWorkingBatteySetting, out notWorkingBattey) == false)
            {
                notWorkingBattey = 30;
            }
            var idleWorkingBatteySetting = com.GetDictValue("空闲车电量");
            int idleWorkingBattey = 75;
            if (int.TryParse(notWorkingBatteySetting, out notWorkingBattey) == false)
            {
                idleWorkingBattey = 75;
            }


            var chargingPile = com.GetDictValue("AllChargingPositions");
            //所有充电位置
            string strAllCharingStation = chargingPile.ToString();

            //1.取出车表所有信息
            var allRms = await rmsvehiclesRepository.GetRMS();

            //2.所有可用的车
            var allRmsC = allRms.Where(a => a.connected == 1 && a.auto == 1 && a.hand_status == 1).ToList();

            // 把current_cell的值收集到一个集合里  过滤掉正在充电的
            var currentCells = allRms.Where(a => a.batteing == 1).Select(r => r.current_cell).ToList();


            // 把充电站字符串按分号分割成数组
            var chargingStations = strAllCharingStation.Split(';');

            // 过滤掉包含current_cell的充电站
            var filteredStations = chargingStations
                .Where(station => !string.IsNullOrWhiteSpace(station))
                .Where(station => !currentCells.Any(cell => station.Contains(cell)))
                .ToList();


            //测试 不让跨层充电  
           var  ifallow = true;

            //有空闲充电位置
            if (filteredStations?.Any() == true)
            {
                HashSet<int> assignedVehicles = new HashSet<int>();
                //过滤掉当前有车的充电位置  进行选车
                foreach (var cell in filteredStations)
                {
                    if (cell is not { })
                    {
                        continue;
                    }

                    #region 当前充电位置的状态

                    //过滤掉禁用的  
                    var count = await wcsDevieRepository.GetWCSDeviceinfo(cell);
                    //当前充电位置 被禁用了就不选了
                    if (count?.Any() == true)
                    {
                        continue;
                    }


                    //过滤掉被锁定的
                    // string cell = $"{item.current_layer:D2}-01-27";
                    var CurLayerCharge = await cellCommonRepository.SelectCellStatus(cell);
                    if (CurLayerCharge.FirstOrDefault().cell_status == 1)
                    {
                        continue;
                    }

                    #endregion

                    #region    1.当前层  和 当前层低电量车辆
                    //取出当前层 增加安全解析，避免格式错误
                    if (!int.TryParse(cell.Substring(0, 2), out int intLayer))
                    {
                        continue; 
                    }
                    var curLayerVehical = allRmsC.Where(a =>
                        a.current_layer == intLayer
                        && a.battey <= notWorkingBattey
                        && a.batteing != 1
                        && a.rms_status == 1
                        && !assignedVehicles.Contains(a.rms_id)
                    ).OrderBy(a=>a.battey).ToList();
                    #endregion

                    #region    1.当前层  和 当前层低电量车辆 FW
                    //取出当前层
                    //int intLayer = Convert.ToInt32(cell.Substring(0, 2));
                    ////低于不分配任务电量且没充电的当前层的车
                    //var curLayerVehical = allRmsC.Where(a => a.current_layer == intLayer && a.battey <= notWorkingBattey && a.batteing != 1 && a.rms_status == 1).ToList();
                    //if (assignedVehicles != null)
                    //{
                    //    curLayerVehical = allRmsC.Where(a => a.current_layer == intLayer && a.battey <= notWorkingBattey && a.batteing != 1 && a.rms_status == 1 && !assignedVehicles.Contains(a.rms_id)).ToList();
                    //}
                    #endregion

                    #region  A.当前层 任务类型小于5的所有任务数   出库 入库 移库
                    var Alltasks = await rMSTaskRepository.GetAllOutTasK(intLayer);
                    #endregion 

                    #region     1.1 当前车低于低电量的车
                    if (curLayerVehical?.Any() == true)
                    {
                        bool isAssigned = false;
                        string SeDevice = $"{180}{intLayer}";
                        foreach (var item in curLayerVehical)
                        {
                            //当前车没任务
                            var havetask = await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id);
                            if (havetask.Count() > 0)
                            {
                                continue;
                            }
                            //没有换层任务
                            var IOControlCount = await interfaceService.SyncOutput("WMS", "ChangeLayer", null, null, item.rms_id);
                            if ((IOControlCount == null || Convert.ToInt32(IOControlCount) == 0))
                            {
                                if (item.current_cell == cell)
                                {
                                    #region  充电任务97
                                    //判断段当前车位置是不是充电位置，是的话直接发送充电指令
                                    var bean = new RMSTasks
                                    {

                                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                                        Relative_task_no = -1,
                                        Start_Device = Convert.ToInt32(SeDevice),
                                        End_Device = Convert.ToInt32(SeDevice),
                                        Start_cell = cell,
                                        Current_Cell = "0",
                                        End_Cell = cell,
                                        Rms_Id = item.rms_id,
                                        Rms_no = item.rms_id,
                                        pallet_barcode = item.rms_id.ToString(),
                                        status = 4, //已经选完车了
                                                    //  Rms_no = Convert.ToInt32(rmsCar.rms_name),
                                        origin_pallet_barcode = "-",
                                        deal_flag = 0,
                                        task_level = 0,
                                        remark = "直接充电任务",
                                        task_kind = 97,
                                        br_back = 0,
                                        create_time = DateTime.Now,
                                        Start_Z = intLayer,
                                        End_Z = intLayer,
                                        Error_SplitStatus = 0
                                    };
                                    await CreateBetteyTaskAsync(bean);
                                    #endregion
                                }
                                else
                                {
                                    #region  充电任务99
                                    //判断段当前车位置是不是充电位置，是的话直接发送充电指令
                                    var bean = new RMSTasks
                                    {

                                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                                        Relative_task_no = -1,
                                        Start_Device = Convert.ToInt32(SeDevice),
                                        End_Device = Convert.ToInt32(SeDevice),
                                        Start_cell = cell,
                                        Current_Cell = "0",
                                        End_Cell = cell,
                                        Rms_Id = item.rms_id,
                                        Rms_no = item.rms_id,
                                        pallet_barcode = item.rms_id.ToString(),
                                        status = 1, //已经选完车了
                                                    //  Rms_no = Convert.ToInt32(rmsCar.rms_name),
                                        origin_pallet_barcode = "-",
                                        deal_flag = 0,
                                        task_level = 0,
                                        remark = "充电任务",
                                        task_kind = 99,
                                        br_back = 0,
                                        create_time = DateTime.Now,
                                        Start_Z = intLayer,
                                        End_Z = intLayer,
                                        Error_SplitStatus = 0
                                    };
                                    await CreateBetteyTaskAsync(bean);
                                    #endregion
                                }
                                assignedVehicles.Add(item.rms_id);
                                isAssigned = true;
                            }
                           
                            break;
                        }
                        //选下一个充电位置
                        if (isAssigned)
                        {
                            continue;
                        }
                    }
                    #endregion

                    #region   2. 空闲时本层选车   
                    if (Alltasks != null && Alltasks.Count() == 0)
                    {

                        #region    2. 电量最低的空闲车辆
                        //电量最低的空闲车    当前层任务数小于2 且当前车
                        //// 没有 不分配任务的电量  车 选电量低于 75  空闲的车去充电   ， 电量不满足的 选空闲电量最低的去充电
                        //var curLayerVehicalanother = allRmsC.Where(a => a.current_layer == intLayer && a.battey <= 75 && a.batteing != 1 && a.rms_status == 1).OrderBy(a => a.battey).ToList();
                        //if (assignedVehicles != null)
                        //{
                        //    curLayerVehicalanother = allRmsC.Where(a => a.current_layer == intLayer && a.battey <= 75 && a.batteing != 1 && a.rms_status == 1 && !assignedVehicles.Contains(a.rms_id)).OrderBy(a => a.battey).ToList();
                        //}
                        #endregion

                        #region    2. 电量最低的空闲车辆
                        var curLayerVehicalanother = allRmsC.Where(a =>
                            a.current_layer == intLayer
                            && a.battey <= idleWorkingBattey
                            && a.batteing != 1
                            && a.rms_status == 1
                            && !assignedVehicles.Contains(a.rms_id)
                        ).OrderBy(a => a.battey).ToList();
                        #endregion

                        #region 2.1 低电量空闲 选车充电
                        if (curLayerVehicalanother?.Any() == true)
                        {
                            //当前层任务数少于2 第一台车就去充电
                            //Rms_vehicles curSelectCar = new Rms_vehicles();
                            Rms_vehicles curSelectCar = null;
                            bool isAssigned = false;
                            foreach (var item in curLayerVehicalanother)
                            {
                                //当前车所有任务
                                var havetask = await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id);
                                if (havetask.Count() > 0)
                                {
                                    continue;
                                }
                                curSelectCar = item;

                                break;
                            }

                            if (curSelectCar != null)
                            {
                                var curAllTask = await rMSTaskRepository.GetAllOutTasK(intLayer);
                                var IOControlCount = await interfaceService.SyncOutput("WMS", "ChangeLayer", null, null, curSelectCar.rms_id);
                                if (curAllTask.Count() <= 2 && (IOControlCount == null || Convert.ToInt32(IOControlCount) == 0))
                                {
                                    string SeDevice = $"{180}{intLayer}";
                                    if (curSelectCar.current_cell == cell)
                                    {
                                        #region 充电任务 97

                                        var bean = new RMSTasks
                                        {
                                            Task_no = await com.GetRmsTaskNo(serviceProvider),
                                            Relative_task_no = -1,
                                            Start_Device = Convert.ToInt32(SeDevice),
                                            End_Device = Convert.ToInt32(SeDevice),
                                            Start_cell = cell,
                                            Current_Cell = "0",
                                            End_Cell = cell,
                                            Rms_Id = curSelectCar.rms_id,
                                            Rms_no = curSelectCar.rms_id,
                                            pallet_barcode = curSelectCar.rms_id.ToString(),
                                            status = 4,
                                            origin_pallet_barcode = "-",
                                            deal_flag = 0,
                                            task_level = 0,
                                            remark = "充电任务",
                                            task_kind = 97,
                                            br_back = 0,
                                            create_time = DateTime.Now,
                                            Start_Z = intLayer,
                                            End_Z = intLayer,
                                            Error_SplitStatus = 0
                                        };
                                        await CreateBetteyTaskAsync(bean);
                                        #endregion
                                    }
                                    else
                                    {
                                        #region 充电任务 99

                                        var bean = new RMSTasks
                                        {
                                            Task_no = await com.GetRmsTaskNo(serviceProvider),
                                            Relative_task_no = -1,
                                            Start_Device = Convert.ToInt32(SeDevice),
                                            End_Device = Convert.ToInt32(SeDevice),
                                            Start_cell = cell,
                                            Current_Cell = "0",
                                            End_Cell = cell,
                                            Rms_Id = curSelectCar.rms_id,
                                            Rms_no = curSelectCar.rms_id,
                                            pallet_barcode = curSelectCar.rms_id.ToString(),
                                            status = 1,
                                            origin_pallet_barcode = "-",
                                            deal_flag = 0,
                                            task_level = 0,
                                            remark = "充电任务",
                                            task_kind = 99,
                                            br_back = 0,
                                            create_time = DateTime.Now,
                                            Start_Z = intLayer,
                                            End_Z = intLayer,
                                            Error_SplitStatus = 0
                                        };
                                        await CreateBetteyTaskAsync(bean);
                                        #endregion
                                    }




                                    assignedVehicles.Add(curSelectCar.rms_id);
                                    isAssigned = true;
                                }
                                //选下一个充电位置
                                if (isAssigned)
                                {
                                    continue;
                                }
                            }

                        }
                        #endregion

                    }

                    #endregion

                    #region    3.跨层选车 
                    if (Alltasks != null && Alltasks.Count() == 0 && ifallow)
                    {
                        #region  1.当前层没满足条件的车   选个跨层的车来充电  跨层低电量的
                        ////当前层没车 选跨层来充电  跨层选一个  不分配任务的电量
                        //var curLayerVehicalCross = allRmsC.Where(a => a.current_layer != intLayer && a.battey <= notWorkingBattey && a.batteing != 1 && a.rms_status == 1).OrderBy(a => a.battey).ToList();

                        //if (assignedVehicles != null)
                        //{
                        //    curLayerVehicalCross = allRmsC.Where(a => a.current_layer != intLayer && a.battey <= notWorkingBattey && a.batteing != 1 && a.rms_status == 1 && !assignedVehicles.Contains(a.rms_id)).OrderBy(a => a.battey).ToList();
                        //}
                        #endregion

                        #region  1.当前层没满足条件的车   选个跨层的车来充电  跨层低电量的
                        // 合并重复筛选逻辑
                        var curLayerVehicalCross = allRmsC.Where(a =>
                            a.current_layer != intLayer
                            && a.battey <= notWorkingBattey
                            && a.batteing != 1
                            && a.rms_status == 1
                            && !assignedVehicles.Contains(a.rms_id)
                        ).OrderBy(a => a.battey).ToList();
                        #endregion

                        #region 跨层充电 不限制  只需要判断下当前层充电位置有没有车  被 没被禁用
                        if (curLayerVehicalCross?.Any() == true)
                        {
                            //Rms_vehicles curSelectCar = new Rms_vehicles();
                            Rms_vehicles curSelectCar = null;
                            bool isAssigned = false;
                            foreach (var item in curLayerVehicalCross)
                            {
                               // var currentCellChargre = item.current_cell.Substring(0,2)+ cell.Substring(2);
                                string currentCellChargre = $"{item.current_cell.Substring(0, 2):D2}-{cell.Substring(3)}";
                                //当前车本层充电位置空闲
                                var cellCharge = com.GetCellFromZXY(cell);
                                if (cellCharge.cell_status != 0)
                                {
                                    continue;
                                }

                                //当前车没充电任务
                                var havetask = await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id);
                                if (havetask.Count() > 0)
                                {
                                    continue;
                                }
                                //当前车在充电位
                                if (strAllCharingStation.Contains(item.current_cell))
                                {
                                    continue;
                                }
                          

                                curSelectCar = item;
                                break;
                            }

                            if (curSelectCar != null && curSelectCar.rms_id !=0)
                            {
                                string prefix = $"{curSelectCar.current_layer:D2}-";
                                //判断当前层充电位被锁定没有
                                var resultstrAllCharingStation = strAllCharingStation.Split(';')
                                             .Where(s => !string.IsNullOrWhiteSpace(s))
                                             .Where(s => s.StartsWith(prefix))
                                             .ToList();
                                //string CurrCharge = $"{curSelectCar.current_layer:D2}-02-18";
                                string CurrCharge = string.Empty;
                                foreach (var item in resultstrAllCharingStation)
                                {
                                    CurrCharge = item;
                                    var AnotCurLayerCharge = await cellCommonRepository.SelectCellStatus(CurrCharge);
                                    var IOControlCount = await interfaceService.SyncOutput("WMS", "ChangeLayer", null, null, curSelectCar.rms_id);
                                    if (AnotCurLayerCharge?.FirstOrDefault().cell_status != 0 && (IOControlCount == null || Convert.ToInt32(IOControlCount) == 0))
                                    {
                                        //大于2条任务不进行跨层充电
                                        //if (curAllTask.Count() >= 2) { continue; }
                                        string SeDevice = $"{180}{curSelectCar.current_layer}";
                                        string EnDevice = $"{180}{intLayer}";
                                        var bean = new RMSTasks
                                        {
                                            Task_no = await com.GetRmsTaskNo(serviceProvider),
                                            Relative_task_no = -1,
                                            Start_Device = Convert.ToInt32(SeDevice),
                                            End_Device = Convert.ToInt32(EnDevice),
                                            Start_cell = curSelectCar.current_cell,
                                            Current_Cell = "0",
                                            End_Cell = cell,
                                            Rms_Id = curSelectCar.rms_id,
                                            Rms_no = curSelectCar.rms_id,
                                            pallet_barcode = curSelectCar.rms_id.ToString(),
                                            status = 1,
                                            origin_pallet_barcode = "-",
                                            deal_flag = 0,
                                            task_level = 0,
                                            remark = "充电任务",
                                            task_kind = 5,
                                            br_back = 0,
                                            create_time = DateTime.Now,
                                            Start_Z = intLayer,
                                            End_Z = intLayer,
                                            Error_SplitStatus = 0
                                        };
                                        await CreateCrossBetteyTaskAsync(bean);
                                        _logger.LogInformation(1, "AutoBettey***充电跨层****" + curSelectCar.rms_id.ToString());
                                        assignedVehicles.Add(curSelectCar.rms_id);
                                        isAssigned = true;
                                        break;
                                    }
                                    continue;
                                }
                            }

                        }
                        #endregion
                    }

                    #endregion
                }

            }
            else
            {
                //按层判断 遍历 
                //取出电量低于60的车
                //判断当前层充电位的车电量大于90的 给当前充电位结束充电 生成个命令字6的充电结束
                //4层
                var selectCar = allRmsC.Where(a => a.battey <= 40).ToList();
                foreach (var item in selectCar)
                {
                    var IOControlCount = await interfaceService.SyncOutput("WMS", "ChangeLayer", null, null, item.rms_id);
                    if (IOControlCount !=null || Convert.ToInt32(IOControlCount)!=0)
                    {
                        continue;
                    }
                    string prefix = $"{item.current_layer:D2}-";
                    //判断当前层充电位被锁定没有
                    var resultstrAllCharingStation = strAllCharingStation.Split(';')
                                 .Where(s => !string.IsNullOrWhiteSpace(s))
                                 .Where(s => s.StartsWith(prefix))
                                 .ToList();
                    //string CurrCharge = $"{curSelectCar.current_layer:D2}-02-18";
                    //string cell = $"{item.current_layer:D2}-02-18";
                    string cell = string.Empty;
                    bool CurrCharge = false;
                    foreach (var itemCell in resultstrAllCharingStation)
                    {
                        cell = itemCell;

                        //过滤掉禁用的  
                        var count = await wcsDevieRepository.GetWCSDeviceinfo(cell);
                        //当前充电位置 被禁用了就不选了
                        if (count?.Any() == true)
                        {
                            continue;
                        }




                        //判断当前层的充电位的车 的电量 >80  给当前车结束充电
                        var currentCellCar = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(cell);
                        if (currentCellCar?.Any() == true)
                        {
                            if (currentCellCar.FirstOrDefault().battey >= 60)
                            {
                                #region 当前层充电任务
                                //当前车没有充电任务 
                                var curCount = await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id);
                                if (curCount.Count == 0)
                                {
                                    if (currentCellCar.FirstOrDefault().batteing == 1)
                                    {
                                        //结束当前车充电任务  
                                        string SeDevice1 = $"{180}{item.current_layer}";
                                        var bean11 = new RMSTasks
                                        {
                                            Task_no = await com.GetRmsTaskNo(serviceProvider),
                                            Relative_task_no = -1,
                                            Start_Device = Convert.ToInt32(SeDevice1),
                                            End_Device = Convert.ToInt32(SeDevice1),
                                            Start_cell = cell,
                                            Current_Cell = "0",
                                            End_Cell = cell,
                                            Rms_Id = currentCellCar.FirstOrDefault().rms_id,
                                            Rms_no = currentCellCar.FirstOrDefault().rms_id,
                                            pallet_barcode = currentCellCar.FirstOrDefault().rms_id.ToString(),
                                            status = 4,
                                            origin_pallet_barcode = "-",
                                            deal_flag = 0,
                                            task_level = 0,
                                            remark = "充电结束",
                                            task_kind = 98,
                                            br_back = 0,
                                            create_time = DateTime.Now,
                                            Start_Z = item.current_layer,
                                            End_Z = item.current_layer,
                                            Error_SplitStatus = 0
                                        };
                                        await CreateBetteyTaskAsync(bean11);
                                    }

                                    //生成当前车的充电
                                    //int intLLayer = Convert.ToInt32(item.current_cell);
                                    if (!int.TryParse(item.current_cell, out int intLLayer))
                                    {
                                        continue;
                                    }
                                    string SeDevice = $"{180}{item.current_cell}";

                                    var bean = new RMSTasks
                                    {
                                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                                        Relative_task_no = -1,
                                        Start_Device = Convert.ToInt32(SeDevice),
                                        End_Device = Convert.ToInt32(SeDevice),
                                        Start_cell = cell,
                                        Current_Cell = "0",
                                        End_Cell = cell,
                                        Rms_Id = item.rms_id,
                                        Rms_no = item.rms_id,
                                        pallet_barcode = item.rms_id.ToString(),
                                        status = 1,
                                        origin_pallet_barcode = "-",
                                        deal_flag = 0,
                                        task_level = 0,
                                        remark = "充电任务",
                                        task_kind = 99,
                                        br_back = 0,
                                        create_time = DateTime.Now,
                                        Start_Z = intLLayer,
                                        End_Z = intLLayer,
                                        Error_SplitStatus = 0
                                    };
                                    await CreateBetteyTaskAsync(bean);
                                    CurrCharge = true;
                                    break;
                                }
                                #endregion
                            }
                        }
                        else
                        {
                            //生成当前车去充电
                            var curCount = await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id);
                            if (curCount.Count == 0)
                            {
                                if (!int.TryParse(item.current_cell, out int intLLayer))
                                {
                                    continue;
                                }
                                //生成当前车的充电
                                //int intLLayer = Convert.ToInt32(item.current_cell);
                                string SeDevice = $"{180}{item.current_cell}";

                                if (item.current_cell == cell)
                                {
                                    var bean = new RMSTasks
                                    {
                                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                                        Relative_task_no = -1,
                                        Start_Device = Convert.ToInt32(SeDevice),
                                        End_Device = Convert.ToInt32(SeDevice),
                                        Start_cell = cell,
                                        Current_Cell = "0",
                                        End_Cell = cell,
                                        Rms_Id = item.rms_id,
                                        Rms_no = item.rms_id,
                                        pallet_barcode = item.rms_id.ToString(),
                                        status = 4,
                                        origin_pallet_barcode = "-",
                                        deal_flag = 0,
                                        task_level = 0,
                                        remark = "直接充电任务",
                                        task_kind = 97,
                                        br_back = 0,
                                        create_time = DateTime.Now,
                                        Start_Z = intLLayer,
                                        End_Z = intLLayer,
                                        Error_SplitStatus = 0
                                    };
                                    await CreateBetteyTaskAsync(bean);
                                    CurrCharge = true;
                                }
                                else
                                {
                                    var bean = new RMSTasks
                                    {
                                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                                        Relative_task_no = -1,
                                        Start_Device = Convert.ToInt32(SeDevice),
                                        End_Device = Convert.ToInt32(SeDevice),
                                        Start_cell = cell,
                                        Current_Cell = "0",
                                        End_Cell = cell,
                                        Rms_Id = item.rms_id,
                                        Rms_no = item.rms_id,
                                        pallet_barcode = item.rms_id.ToString(),
                                        status = 1,
                                        origin_pallet_barcode = "-",
                                        deal_flag = 0,
                                        task_level = 0,
                                        remark = "充电任务",
                                        task_kind = 99,
                                        br_back = 0,
                                        create_time = DateTime.Now,
                                        Start_Z = intLLayer,
                                        End_Z = intLLayer,
                                        Error_SplitStatus = 0
                                    };
                                    await CreateBetteyTaskAsync(bean);
                                    CurrCharge = true;
                                }
                            }
                        }
                    }

                    //到这就是没有空闲充电位置了    强迫别人不能吃饭
                    if (CurrCharge == false)
                    {
                        #region   跨层充电任务
                        //排序所有充电车电量 
                        var sortVehical = allRmsC.Where(a => a.batteing == 1 && strAllCharingStation.Contains(a.current_cell) && a.current_layer != item.current_layer).OrderBy(a => a.battey).ToList();
                        foreach (var itemsortVehical in sortVehical)
                        {
                            //有大于70的在充电的
                            if (itemsortVehical.battey > 80 && ifallow)
                            {
                                //判断当前选中 车跟当前车是不是同层是同层  本层充电 
                                //不是同层跨层充电
                                //当前车没有充电任务 
                                var curCount = await rMSTaskRepository.GetCurrentVehicleTask(item.rms_id);
                                if (curCount.Count == 0)
                                {
                                    string SeDevice = $"{180}{item.current_layer}";
                                    string EnDevice = $"{180}{itemsortVehical.current_layer}";

                                    var currCell = itemsortVehical.current_cell;
                                    var anthoVehical = itemsortVehical.rms_id;
                                    var anotherLayer = itemsortVehical.current_layer;

                                    string AntoherCell = currCell;

                                    if (itemsortVehical.batteing == 1)
                                    {
                                        //结束当前车充电结束任务  
                                        var bean = new RMSTasks
                                        {
                                            Task_no = await com.GetRmsTaskNo(serviceProvider),
                                            Relative_task_no = -1,
                                            Start_Device = Convert.ToInt32(EnDevice),
                                            End_Device = Convert.ToInt32(EnDevice),
                                            Start_cell = currCell,
                                            Current_Cell = "0",
                                            End_Cell = currCell,
                                            Rms_Id = anthoVehical,
                                            Rms_no = anthoVehical,
                                            pallet_barcode = anthoVehical.ToString(),
                                            status = 4,
                                            origin_pallet_barcode = "-",
                                            deal_flag = 0,
                                            task_level = 0,
                                            remark = "充电结束",
                                            task_kind = 98,
                                            br_back = 0,
                                            create_time = DateTime.Now,
                                            Start_Z = anotherLayer,
                                            End_Z = anotherLayer,
                                            Error_SplitStatus = 0
                                        };
                                        await CreateBetteyTaskAsync(bean);
                                    }

                                    //生成当前车的跨层充电
                                    var bean1 = new RMSTasks
                                    {
                                        Task_no = await com.GetRmsTaskNo(serviceProvider),
                                        Relative_task_no = -1,
                                        Start_Device = Convert.ToInt32(SeDevice),
                                        End_Device = Convert.ToInt32(EnDevice),
                                        Start_cell = item.current_cell,
                                        Current_Cell = "0",
                                        End_Cell = AntoherCell,
                                        Rms_Id = item.rms_id,
                                        Rms_no = item.rms_id,
                                        pallet_barcode = item.rms_id.ToString(),
                                        status = 1,
                                        origin_pallet_barcode = "-",
                                        deal_flag = 0,
                                        task_level = 0,
                                        remark = "跨层充电任务",
                                        task_kind = 5,
                                        br_back = 0,
                                        create_time = DateTime.Now,
                                        Start_Z = anotherLayer,
                                        End_Z = anotherLayer,
                                        Error_SplitStatus = 0
                                    };
                                    await CreateCrossBetteyTaskAsync(bean1);
                                    _logger.LogInformation(1, "AutoBettey***充电跨层2****" + item.rms_id.ToString());
                                }
                            }
                        }
                        #endregion
                    }
                }
            }
        }





        /// <summary>
        /// 1.本层充电
        /// CrossLayer  0-不跨层   1- 跨层
        /// int StartDevice
        /// int EndDevice
        /// 1给充电位置加锁  0 解锁
        /// </summary>
        /// <returns></returns>
        public async Task<bool> CreateBetteyTaskAsync(RMSTasks rMSTasks)
        {

            //锁定下当前充电位置   充电位置 是终点
            if (rMSTasks.task_kind == 99)
            {
                // await  wcsDevieRepository.UpdateState(rMSTasks.End_Cell, 1);
                var kkk = await cellCommonRepository.UpdateAsyncCellStatus(rMSTasks.End_Cell, 1, 1);
                if (kkk)
                {
                    await socketConnection.Broadcast(rMSTasks.End_Cell, new JObject() { ["loaded"] = 1, ["state"] = "offline" });
                }

            }

            var re = await rMSTaskRepository.RMSInsertNewTask(rMSTasks);
            return re;


        }
        /// <summary>
        /// 跨层任务生成
        /// </summary>
        /// <param name="CrossLayer"></param>
        /// <param name="rMSTasks"></param>
        /// <returns></returns>
        public async Task CreateCrossBetteyTaskAsync( RMSTasks rMSTasks)
        {
            //判断下充电换层任务数 和 正常换层任务数  
            //取出所有的换层 任务数  每次只能执行一个换层任务不让批量执行
            var count = await interfaceService.SyncOutput("WMS", "Cross", null, null, rMSTasks.Rms_Id);
            if (Convert.ToInt32(count) == 0)
            {
                var SafetyLaycount = com.GetDictValue("AllChargingPositions");
                string strAllCharingStation = SafetyLaycount;

                if (strAllCharingStation.Contains(rMSTasks.End_Cell))
                {
                    await cellCommonRepository.UpdateAsyncCellStatus(rMSTasks.End_Cell, 1, 1);
                }
                //await wcsDevieRepository.UpdateState(rMSTasks.End_Cell, 1);
                var parameter = new JObject
                {
                    ["id"] = rMSTasks.task_kind,
                    ["Device"] = rMSTasks.Rms_Id,
                    ["barcode"] = rMSTasks.pallet_barcode,
                    ["startCell"] = rMSTasks.Start_cell,
                    ["endCell"] = rMSTasks.End_Cell,
                    ["Timestamp"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["Warehouse"] = 1

                };

                //await wcsDevieRepository.UpdateState(rMSTasks.End_Cell, 1);
                var a = await interfaceService.SyncOutput("WMS", "InsertCross", null, null, parameter) as JObject;
            }
        }


    }
}
