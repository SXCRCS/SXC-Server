using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Microsoft.Extensions.Logging;
using Mysqlx.Crud;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{

    



    /// <summary>
    /// 接收数据命令处理程序
    /// KingKUn 1.0 Step8：订阅升级——车态 Publish 到 VehicleRuntimeStore；占格走 CellLease 升序解锁。
    /// </summary>
    public sealed class AutoReceiveFourCommandHandler(
        ILogger<AutoReceiveFourCommand> logger,  // 日志
        IServiceProvider serviceProvider,           // 服务供应商
        ICommandBus commandBus,                     // 命令总线
        INotification notification,                 // 总线通知
        IDeviceRepository deviceRepository,          // 设备仓库
        IWcsDevieRepository wcsDevieRepository,
        CGetInfo cGetInfo,
        CommonOption com,
        IRmsvehiclesRepository rmsvehiclesRepository,
        IRmsInstructionsRepository rmsInstructionsRepository,
        ICellCommonRepository cellCommonRepository,
        IRMSTaskRepository rMSTaskRepository,
        // KingKUn 1.0 Step8：车辆热态 Store（本 Handler 为唯一高频写者）
        VehicleRuntimeStore vehicleRuntimeStore
    ) : CommandHandler<AutoReceiveFourCommand>
    {
        #region KingKUn 1.0 Step8 订阅脚手架（车态内存 + 占格升序）
        // 【旧】解码 → CGetInfo → Trigger 多 Handler 无序写 V/C/I，与调度抢同一批行锁。
        // 【新】解码 → CGetInfo + VehicleRuntimeStore.Publish → Trigger；解锁经 CellLease 升序。
        // KingKUn 1.0 Step8：Publish 车态热缓存，供调度门控只读
        private static bool UseVehicleRuntimeStore = true;
        // KingKUn 1.0 Step8：UpdateCellLocked 走 CellLease 升序解锁（关则回退路径序旧循环）
        private static bool UseCellLeaseUnlock = true;
        // Step8 观测日志
        private static bool EnableReceiveScaffoldLog = true;
        #endregion

        //Update KUn 109.0: 按设备 static 互斥；异常路径 finally 必放锁，避免订阅假死；字典项常驻不 TryRemove
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _deviceSemaphores = new();

        //Update KUn 110.0: 完成态 Status 限频（按设备记录上次 Trigger 时间）
        private static readonly ConcurrentDictionary<int, DateTime> _lastCompleteStatusTriggerUtc = new();
        private const double CompleteStatusMinIntervalSeconds = 2;

        //Update KUn 113.0: 车表弱字段（电量等）限频；运行/故障立即写
        private static readonly ConcurrentDictionary<int, VehicleSoftStamp> _vehicleSoftStamp = new();
        private const double VehicleSoftMinIntervalSeconds = 3;

        private sealed class VehicleSoftStamp
        {
            public string StatusKey { get; set; } = "";
            public string SoftKey { get; set; } = "";
            public DateTime SoftWriteUtc { get; set; } = DateTime.MinValue;
        }


        //private static readonly SemaphoreSlim _globalTaskLockFour = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 处理程序 订阅状态上来了
        /// 1.关于四项车  大更新 
        /// 1.1更新车坐标
        /// 1.2更新车电量
        /// 1.3遥控手动还是自动
        /// 1.4低电量触发充电
        /// 1.5光电存到内存中
        /// 1.6任务完成状态
        /// 输送机 
        /// 1.处理开关状态
        /// 2.任务号状态
        /// 3.完成状态
        /// 4.运行状态
        /// </summary>
        public override async Task Handle(AutoReceiveFourCommand command, CancellationToken cancellationToken)
        {
            if (!command.ValidationResult.IsValid)
            {
                return;
            }

            var deviceKey = command.Device.ToString();
            var sem = _deviceSemaphores.GetOrAdd(deviceKey, _ => new SemaphoreSlim(1, 1));
            // 同设备上一帧未结束则丢本帧，避免排队拖死；靠 PLC 下轮/完成态重试补
            if (!await sem.WaitAsync(0, cancellationToken))
            {
                logger.LogInformation(1, "AutoReceiveFour同设备忙跳过****设备:" + deviceKey);
                return;
            }
            try
            {
                // KingKUn 1.0 Step8.1：解锁/加锁开关拆开，互不覆盖
                VehicleRuntimeStore.Enabled = UseVehicleRuntimeStore;
                CellLeaseService.UseSortedUnlock = UseCellLeaseUnlock;

                //await _globalTaskLockFour.WaitAsync(cancellationToken);
                if (command.ValidationResult.IsValid)
                {

                    var timestamp = DateTime.Now;
                    // 解析数据 Kevin
                    var device = await wcsDevieRepository.GetDevice(command.Device);
                    var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                    var data = command.Data != null ? await driver.DecodeInput(device, command.Data) :
                        new Data
                        {
                            //["value"] = device.Data,
                            //["loaded"] = device.Loaded,
                            //["state"] = nameof(DeviceState.Offline),
                            //["error"] = device.Error,
                            //["instruction"] = device.Instruction,
                            Raw = device.Data,
                            Loaded = device.Loaded,
                            State = DeviceState.Offline,
                            Error = device.Error,
                            Instruction = device.Instruction
                        };
                    if (data == null)
                    {
                        logger.LogWarning(DomainParameter.LogEventId,
                            "收到下位机的意外消息：设备【{Device}】，内容【{Content}】。",
                            device.DeviceId.ToString(),
                            string.Join(',', command.Data.Select(i => $"0x{i:X2}")));
                    }
                    else
                    {
                        //byte[] ack = null;
                        //if (data.ContainsKey("ack"))
                        //{
                        //    ack = data.Value<byte[]>("ack");
                        //    data.Remove("ack");
                        //}
                        //// 刷新状态
                        //var loaded = data.Value<int?>("loaded") ?? device.Loaded;
                        //var state = Enum.TryParse<DeviceState>(data.Value<string>("state"), out var e) ? e : device.State;
                        //var error = data.Value<int?>("error") ?? device.Error;
                        //var instruction = data.Value<int?>("instruction") ?? device.Instruction;
                        //var locked = (state != DeviceState.Idle && instruction == device.lock_status) ? 0 : device.lock_status;
                        // await deviceRepository.RefreshDevice(command.Device, loaded, state, error, instruction, locked, data["value"] as JObject,
                        //   (state != device.State || (state == DeviceState.Error && error != device.Error)) ? timestamp : null);
                        int intDevice = Convert.ToInt32(command.Device);
                        var devinfo = cGetInfo.GetDeviceInfo(intDevice);
                        byte[] ack = null;
                        try
                        {

                            if (data.ContainsKey("ack"))
                            {
                                ack = data.Value<byte[]>("ack");
                                data.Remove("ack");
                            }


                            // 刷新状态
                            data.Loaded ??= device.Loaded;
                            data.State ??= device.State;
                            data.Error ??= device.Error;
                            data.Instruction ??= device.Instruction;

                            //  await deviceRepository.RefreshDevice(command.Device, data, (data.State != device.State || (data.State == DeviceState.Error && data.Error != device.Error)) ? timestamp : null);

                            //只有四向车 用内存
                            //解析不同类型进行赋值 内存  和 更新数据库


                            //if (1006 == intDevice)
                            //{
                            //    string kk = "";
                            //}                    
                            if (1022 == intDevice)
                            {
                                string kk = "";
                            }

                            int devkind = devinfo.DeviceKind;
                            switch (devkind)
                            {
                                #region  目前 解析的 四向车 ok  扫码器   输送机 Update KUn 2.0
                                //四向车 解析 
                                case 3:
                                    //实际 需要时时关注的 
                                    //1.CommandState 当前命令状态  和 CommandID 当前命令序列号 任务状态
                                    //2.通过当前排列层释放走掉的货位  （1.从任务号中取出当前锁定的货位，2.用当前坐标 释放之前的之前的所有坐标）
                                    //3.当前位置在车表更新
                                    //4.自动手动 和电量百分比


                                    var ExceptHeart = NotEqualExceptHeartBeat(data.Raw, devinfo.ValuePre);


                                    if (ExceptHeart && data.Raw != null)//data.Raw != devinfo.ValuePre
                                    {

                                        var Raw = data.Raw;
                                        int intOldCommandState = devinfo.CommandState;
                                        string oldCurentLocal = devinfo.CurrentLocal;
                                        string oldlastRequestKey = devinfo.CheackCell;
                                        string lastKey = devinfo.CheackVehical;
                                        string oldFault = devinfo.FaultCodeList;
                                        //update KUn 2.0
                                        int oldTaskFlag = devinfo.TaskFlag;
                                        #region 业务逻辑
                                        //心跳是1S 一回  可以拿心跳判断车在不在线  超过



                                        // 1.有货无货  1 有托盘  0 无托盘
                                        devinfo.SplitByte_0 = Raw.Value<int>("PalletState");
                                        //2.控制模式 对应  手动自动   车 hand_status  1自动  0 手动
                                        devinfo.handStatus = Raw.Value<int>("ControlMode");
                                        //3.当前命令字 0 - 默认  1 - 直行  2 - 先换向在直行 3 - 取货 4 -卸货  5 - 充电开始  6 - 充电结束 
                                        devinfo.CommandType = Raw.Value<int>("CommandType");
                                        //4.当前命令序列号   世仓是  每次直行完成才返回    
                                        devinfo.CommandID = Raw.Value<int>("CommandID");
                                        //5.当前命令状态 1-接收成功 2- 检验成功（没用世仓特殊的） 3- 执行中  4 - 成功完成  5 - 校验失败  6 - 执行失败
                                        devinfo.CommandState = Raw.Value<int>("CommandState");
                                        //6.缓存命令序列号  PLC端不清除的    
                                        devinfo.BufferCommandID = Raw.Value<int>("BufCommandID");
                                        //7.缓存命令状态
                                        devinfo.BufferCommandState = Raw.Value<int>("BufCommandState");
                                        //8.当前任务序列号  WCS下发的大任务号
                                        devinfo.TaskID = Raw.Value<int>("TaskID");

                                        //任务标志 记录上一回任务标志的值  Update KUn 2.0
                                        devinfo.TaskFlag = Raw.Value<int>("TaskFlag");
                                        //9.当前列号x = 列 --y  世仓的 牧原二期朝上 X
                                        devinfo.Bay = Raw.Value<int>("Bay");
                                        //10.当前排号 仓 Y= 排 --世仓Y
                                        devinfo.Row = Raw.Value<int>("Row");
                                        //11.层
                                        devinfo.Tier = Raw.Value<int>("Tier");

                                        //11. 当前车的高低中位 1：低位 2：中位 3:高位  0：不在位置  Update KUng 2.0
                                        devinfo.HighStatus = Raw.Value<int>("HighStatus");
                                        //12.电池电量
                                        devinfo.BatteryStatus = Raw.Value<int>("BatteryStatus");
                                        //13.工作状态 0故障 1正常
                                        devinfo.FaultState = Raw.Value<int>("FaultState");
                                        //14.运动状态  0 停止  1 移动
                                        devinfo.MotionStatus = Raw.Value<int>("MotionStatus");
                                        //15.低电量 0 正常   1 底电量异常
                                        devinfo.LowBattery = Raw.Value<int>("LowBattery");
                                        //16.充电状态 0 未充电  1 充电中
                                        devinfo.ChargeStatus = Raw.Value<int>("ChargeStatus");
                                        //17.X运动方向
                                        devinfo.TowardX = Raw.Value<int>("TowardX");
                                        //18.满电状态
                                        devinfo.FullBattery = Raw.Value<int>("FullBattery");
                                        //23.新增回调状态  0:未回调  1：回调中
                                        devinfo.CallBackStatus = Raw.Value<int>("CallBackStatus");
                                        //19.移动速度
                                        devinfo.Speed = Raw.Value<int>("Speed");
                                        //20.故障码1
                                        devinfo.FaultCode1 = Raw.Value<int>("FaultCode1");
                                        //21.故障码2
                                        devinfo.FaultCode2 = Raw.Value<int>("FaultCode2");
                                        //22.托盘条码
                                        devinfo.PalletID = Raw.Value<string>("PalletID");

                                        //小车报警串
                                        devinfo.FaultCodeList = Raw.Value<string>("ErrorList");


                                        string strCurrentCell = $"{devinfo.Tier:D2}-{devinfo.Bay:D2}-{devinfo.Row:D2}";
                                        devinfo.CurrentLocal = strCurrentCell;
                                        //23.汇总
                                        devinfo.ValuePre = Raw;
                                        cGetInfo.SetDeviceInfo(devinfo);

                                        //报警状态 0g故障 1z 正常
                                        int intFaultStatus = devinfo.FaultState;
                                        //记录log用1
                                        int intFaultCode1 = devinfo.FaultCode1;
                                        //记录日志用2
                                        int intFaultCode2 = devinfo.FaultCode2;

                                        //sync 处理 并 行

                                        //1.更新车表
                                        var rms_Vehicle = new Rms_vehicles
                                        {
                                            current_cell = strCurrentCell,
                                            hand_status = devinfo.handStatus,
                                            battey = devinfo.BatteryStatus,
                                            batteing = devinfo.ChargeStatus,
                                            rms_status = devinfo.MotionStatus,
                                            current_layer = devinfo.Tier,
                                            task_no = devinfo.CommandID

                                        };


                                        var insstruction = await rmsInstructionsRepository.SelectByinstructions_no_send(devinfo.CommandID);



                                        //货位表真实   纯校验
                                        var CurTotalH = com.GetCellFromRmsCellCode(strCurrentCell);
                                        if (CurTotalH == null)
                                        {
                                            logger.LogInformation(1, "订阅方法****当前车位置不存在异常***" + strCurrentCell);
                                            break;
                                        }


                                        // ---------------------------------------------------------------------------
                                        // KingKUn 1.0 Step8：车态热缓存 Publish（单写者；调度门控只读）
                                        // 【旧】仅 CGetInfo.SetDeviceInfo；调度仍常依赖车表/重复读内存字段
                                        // 【新】整份快照替换进 VehicleRuntimeStore，带 UpdatedUtc / TTL
                                        // ---------------------------------------------------------------------------
                                        if (UseVehicleRuntimeStore)
                                        {
                                            vehicleRuntimeStore.Publish(new VehicleRuntimeSnapshot
                                            {
                                                DeviceIndex = intDevice,
                                                CurrentLocal = strCurrentCell,
                                                CellCode = CurTotalH.cell_code ?? "",
                                                MotionStatus = devinfo.MotionStatus,
                                                FaultState = intFaultStatus,
                                                HandStatus = devinfo.handStatus,
                                                BatteryStatus = devinfo.BatteryStatus,
                                                ChargeStatus = devinfo.ChargeStatus,
                                                CommandId = devinfo.CommandID,
                                                CommandState = devinfo.CommandState,
                                                Tier = devinfo.Tier,
                                                TaskFlag = devinfo.TaskFlag,
                                                // KingKUn 1.0 Step8.1：朝向进热态
                                                TowardX = devinfo.TowardX,
                                                UpdatedUtc = DateTime.UtcNow
                                            });
                                            if (EnableReceiveScaffoldLog)
                                            {
                                                logger.LogInformation(
                                                    1,
                                                    "[RMS-RECV][KingKUn1.0][Step8.1] PublishRuntime device={0} cell={1} motion={2} toward={3} cmd={4}/{5}",
                                                    intDevice,
                                                    CurTotalH.cell_code,
                                                    devinfo.MotionStatus,
                                                    devinfo.TowardX,
                                                    devinfo.CommandID,
                                                    devinfo.CommandState);
                                            }
                                        }

                                        logger.LogInformation(1, "订阅接收数据****车号****" + intDevice + "*****" + Raw.ToString());
                                        //1.先写更新车表的逻辑
                                        //车表需要更新的  1.current_cell 当前车坐标 - 转换下不能直接更新 查cell_code_rms .当前位置在车表更新 2. hand_status 自动手动 和 battey 电量百分比 3.batteing 0未充电  1 充电中  4.rms_status 对应的
                                        //四向车状态 MotionStatus   5.current_layer   对应Tier  6.task_no 当前正在执行的任务号 7.previousTask_no  当前执行的前序任务号


                                        //  string strCurrentCell = devinfo.Tier.ToString() + devinfo.Row.ToString() + devinfo.Bay.ToString();
                                        //z-x-y
                                        #region 原死锁部分优化
                                        //1.更新车表
                                        //var task1 = UpdateRmsVhicle(rms_Vehicle, strCurrentCell, intFaultStatus, intFaultCode1, intFaultCode2, intDevice, CurTotalH);
                                        //2.更新货位表  根据CellCodeRms  是放货位  需要时时
                                        //1.通过当前任务号 找到当前对应的小任务      小任务号
                                        //2.用当前货位  去修改   

                                        //var task2 = UpdateCellLocked(devinfo.CommandID, strCurrentCell, intDevice, CurTotalH, insstruction);


                                        //await Task.WhenAll(task1, task2);

                                        //3.根据任务状态 更新任务状态  update 四向车小任务表的状态就行 四向车部分不要应答
                                        //CommandState  更新对应的任务状态 1：Received（接收成功）  2：CheckOk（校验成功）3：Executing（执行中）4：Finish（成功完成）5：CheckFailed（校验失败）
                                        //6：ExecuteFail（执行失败）     直接update 不做逻辑判断， 逻辑判断挪到业务 里面 
                                        #endregion

                                        #region

                                        #region 注释部分
                                        //Update KUn 101.0: 去重键改为本轮 Trigger 成功后再写入，避免失败后键已前进、库未提交导致位置卡死
                                        //devinfo.CheackCell = $"{devinfo.CommandID}_{strCurrentCell}_{intDevice}";
                                        //devinfo.CheackVehical = $"{CurTotalH.cell_code}_{intFaultStatus}_{rms_Vehicle.rms_status}_{intDevice}_{strCurrentCell}_{devinfo.BatteryStatus}_{devinfo.ChargeStatus}_{devinfo.handStatus}";




                                        //// 触发事件 更新问题
                                        //await commandBus.Trigger(new AutoReceiveFourEvent
                                        //{
                                        //    rms_Vehicles = rms_Vehicle,
                                        //    strCurrentCell = strCurrentCell,
                                        //    intFaultStatus = intFaultStatus,
                                        //    intFaultCode1 = intFaultCode1,
                                        //    intFaultCode2 = intFaultCode2,
                                        //    intDevice = intDevice,
                                        //    CurTotalH = CurTotalH,
                                        //    CommandID = devinfo.CommandID,
                                        //    instr = insstruction,
                                        //    oldlastRequestKey = oldlastRequestKey,
                                        //    lastKey = lastKey,
                                        //    FaulteTotal = devinfo.FaultCodeList,
                                        //    FaulteOld = oldFault

                                        //}, cancellationToken);


                                        // 触发事件 更新问题
                                        //Update KUn 106.0: 位置/任务键未变不 Trigger 车表+货位
                                        //await commandBus.Trigger(new AutoReceiveFourEvent
                                        //{
                                        //    rms_Vehicles = rms_Vehicle,
                                        //    strCurrentCell = strCurrentCell,
                                        //    intFaultStatus = intFaultStatus,
                                        //    intFaultCode1 = intFaultCode1,
                                        //    intFaultCode2 = intFaultCode2,
                                        //    intDevice = intDevice,
                                        //    CurTotalH = CurTotalH,
                                        //    CommandID = devinfo.CommandID,
                                        //    instr = insstruction,
                                        //    oldlastRequestKey = oldlastRequestKey,
                                        //    lastKey = lastKey,
                                        //    FaulteTotal = devinfo.FaultCodeList,
                                        //    FaulteOld = oldFault
                                        //}, cancellationToken);
                                        //旧版本代码 升级
                                        //var newCellKey = $"{devinfo.CommandID}_{strCurrentCell}_{intDevice}";
                                        //bool touchVehicleCell = string.IsNullOrEmpty(oldlastRequestKey) || oldlastRequestKey != newCellKey;
                                        //if (touchVehicleCell)
                                        //{
                                        //    await commandBus.Trigger(new AutoReceiveFourEvent
                                        //    {
                                        //        rms_Vehicles = rms_Vehicle,
                                        //        strCurrentCell = strCurrentCell,
                                        //        intFaultStatus = intFaultStatus,
                                        //        intFaultCode1 = intFaultCode1,
                                        //        intFaultCode2 = intFaultCode2,
                                        //        intDevice = intDevice,
                                        //        CurTotalH = CurTotalH,
                                        //        CommandID = devinfo.CommandID,
                                        //        instr = insstruction,
                                        //        oldlastRequestKey = oldlastRequestKey,
                                        //        lastKey = lastKey,
                                        //        FaulteTotal = devinfo.FaultCodeList,
                                        //        FaulteOld = oldFault

                                        //    }, cancellationToken);
                                        //}

                                        #endregion



                                        //Update KUn 116.0: 解锁与原逻辑对齐——ExceptHeart 每帧 Trigger，始终带 instr=insstruction；
                                        //仅对 rms_Vehicles 限频（null=不写车表）；UpdateCellLocked 内仍按点去重逐点释放；禁止再把 instr 置 null
                                        var newCellKey = $"{devinfo.CommandID}_{strCurrentCell}_{intDevice}";
                                        var newVehicalKey = $"{CurTotalH.cell_code}_{intFaultStatus}_{rms_Vehicle.rms_status}_{intDevice}_{strCurrentCell}_{devinfo.BatteryStatus}_{devinfo.ChargeStatus}_{devinfo.handStatus}";
                                        var positionChanged1 = !string.Equals(oldCurentLocal, strCurrentCell, StringComparison.Ordinal);
                                        bool touchVehicleCell = positionChanged1
                                            || string.IsNullOrEmpty(oldlastRequestKey)
                                            || oldlastRequestKey != newCellKey;
                                        //Update KUn 113.0: 同点写车表分级——运动/故障立刻写；电量/充电/手自动 ≥5s 限频
                                        var newStatusKey = $"{intFaultStatus}_{rms_Vehicle.rms_status}_{intDevice}";
                                        var newSoftKey = $"{devinfo.BatteryStatus}_{devinfo.ChargeStatus}_{devinfo.handStatus}";
                                        var softStamp = _vehicleSoftStamp.GetOrAdd(intDevice, _ => new VehicleSoftStamp());
                                        var statusChanged = softStamp.StatusKey != newStatusKey;
                                        var softChanged = softStamp.SoftKey != newSoftKey;
                                        var softDue = softChanged && (DateTime.UtcNow - softStamp.SoftWriteUtc).TotalSeconds >= VehicleSoftMinIntervalSeconds;
                                        bool touchVehicleOnly = !touchVehicleCell
                                            && (string.IsNullOrEmpty(lastKey) || statusChanged || softDue);
                                        bool needVehicleWrite = touchVehicleCell || touchVehicleOnly;
                                        await commandBus.Trigger(new AutoReceiveFourEvent
                                        {
                                            // 车表可限频；解锁不依赖车表对象
                                            rms_Vehicles = needVehicleWrite ? rms_Vehicle : null,
                                            strCurrentCell = strCurrentCell,
                                            intFaultStatus = intFaultStatus,
                                            intFaultCode1 = intFaultCode1,
                                            intFaultCode2 = intFaultCode2,
                                            intDevice = intDevice,
                                            CurTotalH = CurTotalH,
                                            CommandID = devinfo.CommandID,
                                            // 与原逻辑一致：始终传小任务列表，由 UpdateCellLocked 自己判断/按点去重
                                            instr = insstruction,
                                            oldlastRequestKey = oldlastRequestKey,
                                            lastKey = lastKey,
                                            FaulteTotal = devinfo.FaultCodeList,
                                            FaulteOld = oldFault,
                                            // 解锁体条件要求 CommandState!=0；原 Trigger 漏传会导致永不进解锁（补上，不改解锁算法）
                                            CommandState = devinfo.CommandState
                                        }, cancellationToken);









                                        #endregion






                                        //var item = insstruction.FirstOrDefault();
                                        //var result = item != null && item.MoreThan20 != 0;
                                        ////0未发送  1已发送 
                                        //if (intOldCommandState != devinfo.CommandState || (string.Equals(item?.Cache_end_cell, "-") && result && devinfo.CommandState ==3))
                                        //{
                                        //var task2 =await UpdateCellLocked(devinfo.CommandID, strCurrentCell, intDevice, CurTotalH, insstruction);
                                        //需要判断下当前任务在小任务中有没有  有在进行任务状态修改
                                        //   var insstruction = await rmsInstructionsRepository.SelectByinstructions_no_send(devinfo.CommandID);
                                        //if (insstruction.Count() > 0)
                                        //Update KUn 103.0: 失败会 RollbackCommandState+throw，门闩只需状态变化；完成态不必特殊放行
                                        //if (insstruction.Count() > 0 && intOldCommandState != devinfo.CommandState)
                                        //Update KUn 106.0: 小任务已是 999 不再打 Status，避免完成成功后空 UPDATE
                                        //if (insstruction.Count() > 0 && intOldCommandState != devinfo.CommandState && insstruction.FirstOrDefault()?.status != 999)
                                        //Update KUn 107.0: 完成态(4)在未到999前须持续可 Trigger——PLC常先报4、后到终点/取放货条件；仅“状态变化”会导致差一格后永远不完成
                                        //if (insstruction.Count() > 0
                                        //    && insstruction.FirstOrDefault()?.status != 999
                                        //    && (intOldCommandState != devinfo.CommandState || devinfo.CommandState == 4))




                                        {
                                            var stateChanged = intOldCommandState != devinfo.CommandState;
                                            var notFinished = insstruction.FirstOrDefault()?.status != 999;
                                            var positionChanged = !string.Equals(oldCurentLocal, strCurrentCell, StringComparison.Ordinal);
                                            var pendingCompleteRetry = false;
                                            if (devinfo.CommandState == 4 && notFinished)
                                            {
                                                var lastUtc = _lastCompleteStatusTriggerUtc.GetOrAdd(intDevice, DateTime.MinValue);
                                                var intervalOk = (DateTime.UtcNow - lastUtc).TotalSeconds >= CompleteStatusMinIntervalSeconds;
                                                pendingCompleteRetry = positionChanged || intervalOk;
                                            }
                                            if (insstruction.Count() > 0 && notFinished && (stateChanged || pendingCompleteRetry))
                                            {
                                                #region 切点事件  触发任务状态修改
                                                if (devinfo.CommandState == 4)
                                                {
                                                    _lastCompleteStatusTriggerUtc[intDevice] = DateTime.UtcNow;
                                                }
                                                AutoReceiveFourEvent FourStatusEvent = new AutoReceiveFourEvent();
                                                FourStatusEvent.BufferCommandState = devinfo.BufferCommandState;
                                                FourStatusEvent.instr = insstruction;
                                                FourStatusEvent.CommandState = devinfo.CommandState;
                                                FourStatusEvent.CommandID = devinfo.CommandID;
                                                FourStatusEvent.EventName = "Status";
                                                FourStatusEvent.TaskID = devinfo.TaskID;
                                                FourStatusEvent.intDevice = intDevice;
                                                FourStatusEvent.CurTotalH = CurTotalH;
                                                FourStatusEvent.SplitByte_0 = devinfo.SplitByte_0;
                                                FourStatusEvent.ChargeStatus = devinfo.ChargeStatus;
                                                FourStatusEvent.BufferCommandID = devinfo.BufferCommandID;
                                                FourStatusEvent.intOldCommandState = intOldCommandState;
                                                await commandBus.Trigger(FourStatusEvent, cancellationToken);
                                                #endregion


                                            }



                                        }
                                        //}

                                        //给换层任务 电气提升机加锁和解锁

                                        #region 电量保护  切点事件
                                        if ((devinfo.BatteryStatus >= 95 || devinfo.FullBattery == 1) && devinfo.ChargeStatus == 1)
                                        {
                                            //满电结束充电标识  有这个标识 触发充电结束事件
                                            AutoReceiveFourEvent FourChargeEvent = new AutoReceiveFourEvent();
                                            FourChargeEvent.EventName = "ChargeEnd";
                                            FourChargeEvent.CurTotalH = CurTotalH;
                                            FourChargeEvent.FullBattery = devinfo.FullBattery;
                                            FourChargeEvent.BatteryStatus = devinfo.BatteryStatus;
                                            FourChargeEvent.Tier = devinfo.Tier;
                                            FourChargeEvent.ChargeStatus = devinfo.ChargeStatus;
                                            FourChargeEvent.intDevice = intDevice;
                                            await commandBus.Trigger(FourChargeEvent, cancellationToken);
                                        }
                                        #endregion

                                        #region 当前位置更新  切点事件   车表联查

                                        //if (oldCurentLocal != devinfo.CurrentLocal)
                                        //{
                                        //    AutoReceiveFourEvent FourCurrentLocal = new AutoReceiveFourEvent();
                                        //    FourCurrentLocal.EventName = "FourCurrentLocal";
                                        //    FourCurrentLocal.CurTotalH = CurTotalH;
                                        //    FourCurrentLocal.CommandID = devinfo.CommandID;
                                        //    FourCurrentLocal.CurrentLocal = devinfo.CurrentLocal;
                                        //    FourCurrentLocal.instr = insstruction;
                                        //    await commandBus.Trigger(FourCurrentLocal, cancellationToken);


                                        //    // 不阻塞订阅
                                        //    //_ = Task.Run(async () =>
                                        //    //{
                                        //    //    try
                                        //    //    {
                                        //    //        AutoReceiveFourEvent FourCurrentLocal = new AutoReceiveFourEvent();
                                        //    //        FourCurrentLocal.EventName = "FourCurrentLocal";
                                        //    //        FourCurrentLocal.CurTotalH = CurTotalH;
                                        //    //        FourCurrentLocal.CommandID = devinfo.CommandID;
                                        //    //        FourCurrentLocal.CurrentLocal = devinfo.CurrentLocal;
                                        //    //        FourCurrentLocal.instr = insstruction;
                                        //    //        await commandBus.Trigger(FourCurrentLocal, cancellationToken);
                                        //    //    }
                                        //    //    catch (Exception ex)
                                        //    //    {
                                        //    //        logger.LogInformation(1, "订阅更新当前位置事件触发失败，当前位置:{CurTotalH}，设备号:{Device},异常:{message}", intDevice, CurTotalH.cell_code,ex.Message);
                                        //    //    }
                                        //    //}, cancellationToken);

                                        //}
                                        #endregion

                                        ////Update KUn 101.0: 本轮事件均成功后再推进去重键（与事务成功路径对齐；异常时不前进，下轮可重试写库）
                                        //devinfo.CheackCell = $"{devinfo.CommandID}_{strCurrentCell}_{intDevice}";
                                        //devinfo.CheackVehical = $"{CurTotalH.cell_code}_{intFaultStatus}_{rms_Vehicle.rms_status}_{intDevice}_{strCurrentCell}_{devinfo.BatteryStatus}_{devinfo.ChargeStatus}_{devinfo.handStatus}";
                                        ////Update KUn 106.0: 仅本轮实际 Trigger 了车表/货位时才推进去重键
                                        //if (touchVehicleCell)
                                        //{
                                        //    devinfo.CheackCell = $"{devinfo.CommandID}_{strCurrentCell}_{intDevice}";
                                        //    devinfo.CheackVehical = $"{CurTotalH.cell_code}_{intFaultStatus}_{rms_Vehicle.rms_status}_{intDevice}_{strCurrentCell}_{devinfo.BatteryStatus}_{devinfo.ChargeStatus}_{devinfo.handStatus}";
                                        //}
                                        //Update KUn 116.0: CheackCell 每帧推进（对齐原解锁去重）；CheackVehical 仅实际写车表时推进
                                        devinfo.CheackCell = newCellKey;
                                        if (needVehicleWrite)
                                        {
                                            devinfo.CheackVehical = newVehicalKey;
                                            softStamp.StatusKey = newStatusKey;
                                            softStamp.SoftKey = newSoftKey;
                                            softStamp.SoftWriteUtc = DateTime.UtcNow;
                                        }
                                        #endregion
                                    }

                                    break;

                                    #endregion
                            }
                        }
                        catch (Exception ex)
                        {

                            logger.LogInformation(1, "四向车订阅方法异常" + ex.ToString());
                            logger.LogInformation(1, "四向车订阅方法异常: {Message}\n堆栈跟踪: {StackTrace}",
                            ex.Message, ex.StackTrace);
                            //Update KUn 101.0: 异常冒泡到 CommandBus（死锁可整命令重试）；完成态禁止只 RollbackCommandState
                            //考虑作个内存回滚程序
                            //if (devinfo.CommandState == 4)
                            //{
                            //    devinfo.RollbackCommandState();
                            //}
                            ////return;
                            //throw new Exception("四向车订阅方法异常", ex);
                            devinfo.RollbackCommandState();
                            throw;
                        }










                        //// 触发事件
                        //await commandBus.Trigger(new AutoReceiveSuccessEvent
                        //{
                        //    Device = device,
                        //    Driver = driver,
                        //    Loaded = loaded,
                        //    State = state,
                        // //   Error = error,
                        //    Instruction = instruction,
                        //    Data = data,
                        //    Timestamp = timestamp
                        //}, cancellationToken);



                        if (notification.Count == 0)
                        {
                            if (ack != null)
                            {
                                Output(nameof(command.Acknowledgment), ack);
                            }
                            if (data.State != device.State)
                            {
                                logger.LogInformation(DomainParameter.LogEventId,
                                    "收到下位机消息：设备【{Device}】，状态【{State0} -> {State1}】，载物【{Loaded}】，故障【{Error}】，指令号【{Instruction}】。",
                                    device.DeviceId,
                                    device.State,
                                    data.State,
                                    data.Loaded,
                                    data.Error,
                                    data.Instruction);
                            }
                        }




                    }
                }
            }
            finally
            {
                sem.Release();
            }
           




        }







        /// <summary>
        /// 
        /// </summary>
        /// <param name="rms_Vehicles"></param>
        /// <param name="strCurrentCell">当前车位置</param>
        /// <param name="intFaultStatus"> //报警状态 0g 1z</param>
        /// <param name="intFaultCode1"></param>
        /// <param name="intFaultCode2"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRmsVhicle(Rms_vehicles rms_Vehicles, string strCurrentCell, int intFaultStatus, int intFaultCode1, int intFaultCode2, int intDevice,WCSCELL CurTotalH)
        {
            //先取出转换的货位
          //  var CurTotalH = com.GetCellFromRmsCellCode(strCurrentCell);
            //当前 货位号 更新
            rms_Vehicles.current_cell = CurTotalH.cell_code;
            //报警码state   0故障  1正常
            if (intFaultStatus == 0)
            {
                rms_Vehicles.rms_status = 30;
            }
            else
            {
               //0 是空闲 1 是运行  转到上位机 1是待机  2 是运行
                rms_Vehicles.rms_status = rms_Vehicles.rms_status switch
                {
                    0 => 1,
                     1=> 2
                };
            }
           

            //对车表进行Update
            return await rmsvehiclesRepository.updateRmsvehicleTable(rms_Vehicles, intDevice,  strCurrentCell);
        }

        /// <summary>
        /// 没用
        /// </summary>
        /// <param name="intTaskNo"></param>
        /// <param name="strCurrentCell"></param>
        /// <param name="intDevice"></param>
        /// <param name="CurTotalH"></param>
        /// <param name="_instr"></param>
        /// <returns></returns>

        public async Task<bool> UpdateCellLocked(int intTaskNo, string strCurrentCell, int intDevice, WCSCELL CurTotalH, List<Rms_instructions> _instr)
        {
            //先取出转换的货位
           // var CurTotalH = com.GetCellFromRmsCellCode(strCurrentCell);

            //取出货位表中对应的RCS自己用的货位号
            string strRealCellCode = CurTotalH.cell_code;
            //取出当前小任务
          
            var instr = _instr.FirstOrDefault();

            if (instr != null)
            {

                #region  换层任务 给提升机解锁
                //加锁考虑在车任务完成时候加
                //1.判断当前任务类型是换层任务
                //2.取出换层的提升机编号  判断当前任务的起点和终点  肯定有一个是提升机 确定提升机号  
                //3.判断当前任务是进提升机 还是出提升机  进提升机 判断当前位置是不是在提升机  在提升机  给提升机写 5-入车完成信号
                //4.出提升机，判断车不在提升机内 给提升机写 6-出车完成信号
                if (instr.CommandType == 5)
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
                    if (sdeviceHoist?.Any() == true)
                    {
                        //提升机号
                        int intLiftNumber = Convert.ToInt32((sdeviceHoist.First()).Id);

                        string strConveyor = $"conveyor{intLayer}";
                        //当前提升机的站台号
                        string  strCurLiftCoorNo = sdeviceHoist.First().Parameter.Value<string>(strConveyor);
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
                                    return false;
                                }
                                // 写入下位机   不await  不影响主线程  
                                _ = (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                                    .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(device, null, InstructionHeader.Flag6))
                                    .ContinueWith(t => {
                                        if (t.IsFaulted)
                                        {
                                            logger.LogInformation("出提升机解锁异常" + t.Exception.ToString());
                                        }
                                    });

                                //更新当前大任务提升机出车锁
                                await rMSTaskRepository.updateChangerLayerLockedOut(rmsTaskChangeLayer.Task_no);
                            }

                        }
                    }

                    #region  注释
                    //进提升机  进车
                    //if (edeviceHoist?.Any() == true)
                    //{
                    //    //提升机号
                    //    int intLiftNumber = Convert.ToInt32((edeviceHoist.First()).Id);
                    //    //当前提升机的站台号
                    //    string strCurLiftCoor = edeviceHoist.First().Parameter.Value<string>(strCoord);
                    //    if (strCurrentCellChangeLayer != strCurLiftCoor)
                    //    {
                    //        if (rmsTaskChangeLayer.ChangerLayerLockedIn != 5)
                    //        {
                    //            //给当前提升机写 5
                    //            var device = await deviceRepository.GetDevice(intLiftNumber.ToString());
                    //            if (device == null)
                    //            {
                    //                return false;
                    //            }
                    //            // 写入下位机
                    //            _ = (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{device.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                    //                 .Write(device.Id, await Factory.CreateDriverInstance(device.Driver, serviceProvider).EncodeOutput(device, null, InstructionHeader.Flag5))
                    //                 .ContinueWith(t => {
                    //                     if (t.IsFaulted)
                    //                     {
                    //                         logger.LogInformation("出提升机解锁异常" + t.Exception.ToString());
                    //                     }
                    //                 });
                    //            //if (exception != null)
                    //            //{
                    //            //    logger.LogInformation("出提升机解锁异常" + exception.ToString());
                    //            //}
                    //            //更新当前大任务提升机出车锁
                    //            await rMSTaskRepository.updateChangerLayerLockedIn(rmsTaskChangeLayer.Task_no);
                    //        }

                    //    }
                    //}
                    #endregion

                }


                #endregion

                //var lockedCell = instr.locked_cell;  
                var lockedCell = string.Join(";",instr.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries));
                if (lockedCell != null)
                {
                    var currentCellInLockedCellLocat = lockedCell.IndexOf(strRealCellCode);
                    if (currentCellInLockedCellLocat != -1)
                    {
                        var needReleaseCell = lockedCell.Substring(0, currentCellInLockedCellLocat);
                        //var re = await cellCommonRepository.UpdateRunStatusRms(0, intDevice, needReleaseCell);
                        //return re;
                        return false;
                    }
                }
            }
            return false;
        }




        /// <summary>
        /// 排除HeartBeat  比较后续
        /// </summary>
        /// <param name="a"></param>
        /// <param name="b"></param>
        /// <returns></returns>
        public bool NotEqualExceptHeartBeat(JObject a, JObject b)
        {
            if (a == null || b == null) return a != b; // 处理null情况

            // 排除HeartBeat后比较所有属性
            return a.Properties()
                   .Where(p => p.Name != "HeartBeat")
                   .Any(prop => !JToken.DeepEquals(prop.Value, b[prop.Name]));
        }






    }
}
