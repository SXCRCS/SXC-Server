using AutoMapper;
using Dapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Events;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Device.States;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Mysqlx.Session;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Azure.Core.HttpHeader;
using static Google.Protobuf.Reflection.FeatureSet.Types;
using static Kean.Domain.Device.Commands.RmsInstructionsScheduleCommand;
using static Org.BouncyCastle.Math.EC.ECCurve;
using static System.Net.Mime.MediaTypeNames;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace Kean.Domain.Device.CommandHandlers
{
 /// <summary>
 /// Update KUn 1.0 四向车发送方法
 /// KingKUn 1.0：调度改造分步进行（Step0→8）。
 /// 详细旧新对照 / 开关 / 日志说明见：
 /// docs/KingKUn1.0-RmsInstructionsSchedule-Implementation.md
 /// </summary>
 
    public sealed class RmsInstructionsScheduleCommandHandler(
          IRMSTaskRepository irmstaskRepository,
          IRmsvehiclesRepository rmsvehiclesRepository,
          IWcsDevieRepository devieRepository,
          AStar astart,
          ILogger<RmsInstructionsScheduleCommand> _logger,
          ICellCommonRepository cellCommonRepository,
          IRmsInstructionsRepository rmsInstructionsRepository,
          CommonOption com,
          BiRang biRang,
          MDevice mDevice,
          CGetInfo cGetInfo,
          PLogicAlgorithm pLogicAlgorithm,
          AutoBettey autoBettey,
          PreProcessing preProcessing,
          IServiceProvider serviceProvider,               // 服务供应商
          ICommandBus commandBus,                         // 命令总线
          IEventBus eventBus,                             // 事件总线
          IMapper mapper,                                 // 模型映射
          AutoBettey  bettey,
          IDeviceRepository deviceRepository,
          CheckABBA checkABBA,
          GuidS guidS,
          IDictDataRepRepository dictDataRepRepository,
          IRmsChangeLayerRepository rmsChangeLayer,
          IV_DeviceMainRepository v_DeviceMainRepository,
          // KingKUn 1.0 Step8：车态热缓存（门控只读）+ 占格升序加锁
          VehicleRuntimeStore vehicleRuntimeStore,
          CellLeaseService cellLeaseService

    ) : CommandHandler<RmsInstructionsScheduleCommand>
    {

        //全局静态锁
        private static readonly SemaphoreSlim _globalLock = new SemaphoreSlim(1, 1);

        #region KingKUn 1.0 Step0 改造脚手架（开关 + 观测；详见 docs/KingKUn1.0-RmsInstructionsSchedule-Implementation.md）
        // ---------------------------------------------------------------------------
        // 【旧思路】一把 _globalLock + foreach 全表队头，一拍内可能连续进多条 Send。
        // 【新思路】默认：Claim 仅 1 条 + 按层锁处理；集合再大也只是候选池，不是连发队列。
        // 回退旧 foreach：UseLayerParallel=false 且 UseLegacyForeach=true（仅紧急对比用）。
        // ---------------------------------------------------------------------------
        // KingKUn 1.0 Step2：一 Job 只 Claim/处理一条指令（主路径强制一拍一条）
        private static bool UseClaimOne = true;
        // KingKUn 1.0 Step3：按拍装载 Snapshot，减少 Send 热路径重复查车/查任务
        private static bool UseLayerSnapshot = true;
        // KingKUn 1.0 Step5：避让先预占货位再 INSERT task100（与 BiRang.UsePassiveEvasionReserve 同步）
        private static bool UseEvasionReserve = true;
        // KingKUn 1.0 Step4：指令 remark 写库冷却（同指令同文案短时间不重复 UPDATE）
        private static bool UseRemarkCooling = true;
        // KingKUn 1.0 Step4：冷却秒数
        private static int RemarkCoolingSeconds = 8;
        // KingKUn 1.0 Step6：Send 管线分阶段日志/编排（便于后续继续搬家）
        private static bool UseSendPipeline = true;
        // KingKUn 1.0 Step7：Claim 短锁 + 按层并行处理（false=回退整段全局锁）
        private static bool UseLayerParallel = true;
        // KingKUn 1.0：紧急回退才打开 —— 全表 foreach 连发（默认 false，主路径禁止 foreach）
        private static bool UseLegacyForeach = false;
        // KingKUn 1.0 Step8：运动门控读 VehicleRuntimeStore（TTL 内）；陈旧回退 CGetInfo
        private static bool UseVehicleRuntimeStore = true;
        // KingKUn 1.0 Step8：Send 加锁走 CellLease 升序（与订阅解锁同序，治死锁）
        private static bool UseCellLeaseLock = true;
        // Step0：是否打印本拍脚手架日志（仅观测，不影响发送）
        private static bool EnableScheduleScaffoldLog = true;
        // KingKUn 1.0：调度拍序号，便于日志串联（jobId）
        private static long _scheduleTickId = 0;
        // KingKUn 1.0 Step3：当前 Send 使用的快照（仅本方法调用栈内有效）
        private ScheduleSnapshot _currentSendSnapshot;
        // KingKUn 1.0 Step4：remark 上次写库时间（key = instructions_no|remark）
        private static readonly ConcurrentDictionary<string, DateTime> _remarkLastWriteUtc = new();
        // KingKUn 1.0 Step7：仅保护「选人/Claim」（短临界区）—— 对比旧 _globalLock 包整段 Handle
        private static readonly SemaphoreSlim _claimLock = new SemaphoreSlim(1, 1);
        // KingKUn 1.0 Step7：按层互斥（同层串行，跨层可并行）—— 对比旧全局一把锁
        private static readonly ConcurrentDictionary<int, SemaphoreSlim> _layerLocks = new();
        #endregion

       
       
        /// <summary>
        /// 四向车小任务调度发送入口
        /// KingKUn 1.0 Step0：脚手架开关与观测日志
        /// KingKUn 1.0 Step1：队头选择抽成独立方法
        /// KingKUn 1.0 Step2：UseClaimOne 时一 Job 只处理一条队头指令；false 时回退原 foreach
        /// KingKUn 1.0 Step3：UseLayerSnapshot 时 Send 内复用车/任务快照
        /// KingKUn 1.0 Step4：UseRemarkCooling 时减少 remark 重复写库
        /// KingKUn 1.0 Step5：UseEvasionReserve 时被动避让先预占再插 task100
        /// KingKUn 1.0 Step6：UseSendPipeline 时 Send 分阶段可观测编排
        /// KingKUn 1.0 Step7：UseLayerParallel 时 Claim 短锁 + 按层处理锁（跨层可并行）
        /// KingKUn 1.0 Step8：UseVehicleRuntimeStore 门控读热态；UseCellLeaseLock 升序加锁
        /// </summary>
        /// <param name="command"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        public override async Task Handle(RmsInstructionsScheduleCommand command, CancellationToken cancellationToken)
        {
            // =====================================================================
            // KingKUn 1.0 Handle 入口（对比旧思路）
            // 【旧】await _globalLock → GetList → foreach 队头 → 每条都 Send → Release
            //      问题：同拍多指令、脏快照、避让/锁格副作用叠加、全局临界区过长
            // 【新·默认 UseLayerParallel=true】
            //      _claimLock(短) → Claim 仅1条 → _layerLocks[层] → 只 Dispatch 这一条 → 结束
            //      rmsInstructions 再多也只是「候选池」，不是一拍连发队列
            // 文档：docs/KingKUn1.0-RmsInstructionsSchedule-Implementation.md
            // =====================================================================
            // KingKUn 1.0 Step0：本拍关联号（只用于日志，不参与业务）
            var jobId = Interlocked.Increment(ref _scheduleTickId);
            var sw = EnableScheduleScaffoldLog ? Stopwatch.StartNew() : null;

            // KingKUn 1.0 Step5：同步避让预占开关到 BiRang
            BiRang.UsePassiveEvasionReserve = UseEvasionReserve;
            // KingKUn 1.0 Step8.1：车态 / 加锁开关独立同步（不覆盖订阅侧 Unlock 开关）
            VehicleRuntimeStore.Enabled = UseVehicleRuntimeStore;
            CellLeaseService.UseSortedLock = UseCellLeaseLock;

            try
            {
                if (EnableScheduleScaffoldLog)
                {
                    _logger.LogInformation(
                        1,
                        "[RMS-SCH][KingKUn1.0][Step6-7] tick start jobId={0} UseClaimOne={1} UseLayerSnapshot={2} UseEvasionReserve={3} UseRemarkCooling={4} UseSendPipeline={5} UseLayerParallel={6} UseVehicleRuntimeStore={7} UseCellLeaseLock={8}",
                        jobId,
                        UseClaimOne,
                        UseLayerSnapshot,
                        UseEvasionReserve,
                        UseRemarkCooling,
                        UseSendPipeline,
                        UseLayerParallel,
                        UseVehicleRuntimeStore,
                        UseCellLeaseLock);
                }

                // ========== KingKUn 1.0 Step7：旧路径 — 整段全局锁（UseLayerParallel=false） ==========
                if (!UseLayerParallel)
                {
                    await _globalLock.WaitAsync(cancellationToken);
                    try
                    {
                        await HandleScheduleBodyAsync(command, jobId, cancellationToken);
                    }
                    finally
                    {
                        _globalLock.Release();
                    }
                    return;
                }

                // ========== KingKUn 1.0 Step7：新路径（默认）— 无 foreach；只 Claim 一条 + 按层锁处理 ==========
                // 若误关 UseClaimOne，不允许静默回 foreach，改为打日志后仍 Claim 一条
                if (!UseClaimOne)
                {
                    _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][Step7][WARN] UseClaimOne=false 已被忽略：主路径强制一拍一条，如需旧 foreach 请开 UseLegacyForeach 并关 UseLayerParallel");
                }

                Rms_instructions claimed = null;
                await _claimLock.WaitAsync(cancellationToken);
                try
                {
                    List<Rms_instructions> all = await rmsInstructionsRepository.GetRMSInstructionsList();
                    claimed = TryClaimNextInstruction(all);
                    if (claimed != null && EnableScheduleScaffoldLog)
                    {
                        _logger.LogInformation(
                            1,
                            "[RMS-SCH][KingKUn1.0][Step7] ClaimedUnderClaimLock jobId={0} instrNo={1} taskNo={2} rmsNo={3} status={4}",
                            jobId,
                            claimed.instructions_no,
                            claimed.task_no,
                            claimed.rms_no,
                            claimed.status);
                    }
                    else if (claimed == null && EnableScheduleScaffoldLog)
                    {
                        _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][Step7] ClaimMiss jobId={0}", jobId);
                    }
                }
                finally
                {
                    _claimLock.Release();
                }

                if (claimed == null)
                {
                    return;
                }

                var layer = await ResolveLayerForInstructionAsync(claimed);
                var layerLock = _layerLocks.GetOrAdd(layer, _ => new SemaphoreSlim(1, 1));
                if (EnableScheduleScaffoldLog)
                {
                    _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][Step7] acquire layerLock layer={0} jobId={1} instrNo={2}", layer, jobId, claimed.instructions_no);
                }

                await layerLock.WaitAsync(cancellationToken);
                try
                {
                    _logger.LogInformation(1, "当前发送的小任务****" + claimed.instructions_no.ToString());
                    await DispatchInstructionByStatus(claimed, command, cancellationToken);
                }
                finally
                {
                    layerLock.Release();
                    if (EnableScheduleScaffoldLog)
                    {
                        _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][Step7] release layerLock layer={0} jobId={1}", layer, jobId);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation(1, "RmsInstructionsScheduleCommandHandler****异常" + ex.Message);
                if (EnableScheduleScaffoldLog)
                {
                    _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][Step7] tick error jobId={0} msg={1}", jobId, ex.Message);
                }
                await commandBus.Notify("RmsInstructionsScheduleCommandHandler", ex.Message);
            }
            finally
            {
                if (EnableScheduleScaffoldLog && sw != null)
                {
                    sw.Stop();
                    _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][Step7] tick end jobId={0} elapsedMs={1}", jobId, sw.ElapsedMilliseconds);
                }
            }
        }

        /// <summary>
        /// KingKUn 1.0 Step7：全局锁路径下的调度体。
        /// 注意：默认也是 ClaimOne（一拍一条），不是 foreach 连发。
        /// 仅当 UseLegacyForeach=true 时才启用下方注释中的旧 foreach（紧急回退）。
        /// </summary>
        private async Task HandleScheduleBodyAsync(
            RmsInstructionsScheduleCommand command,
            long jobId,
            CancellationToken cancellationToken)
        {
            List<Rms_instructions> _rmsInstructions = await rmsInstructionsRepository.GetRMSInstructionsList();
            var rmsInstructions = FilterAndOrderSchedulableInstructions(_rmsInstructions);
            if (rmsInstructions.Count() <= 0)
            {
                return;
            }

            // ========== KingKUn 1.0 主路径：一拍只处理一条（与 Handle 里 Step7 Claim 语义一致） ==========
            if (!UseLegacyForeach)
            {
                var claimed = TryClaimNextInstruction(_rmsInstructions);
                if (claimed != null)
                {
                    if (EnableScheduleScaffoldLog)
                    {
                        _logger.LogInformation(
                            1,
                            "[RMS-SCH][KingKUn1.0][Step2] Claimed jobId={0} instrNo={1} taskNo={2} rmsNo={3} status={4} level={5}",
                            jobId,
                            claimed.instructions_no,
                            claimed.task_no,
                            claimed.rms_no,
                            claimed.status,
                            claimed.instructions_level);
                    }

                    _logger.LogInformation(1, "当前发送的小任务****" + claimed.instructions_no.ToString());
                    await DispatchInstructionByStatus(claimed, command, cancellationToken);
                }
                else if (EnableScheduleScaffoldLog)
                {
                    _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][Step2] ClaimMiss jobId={0}（无可处理队头）", jobId);
                }

                return;
            }

            // ========== KingKUn 1.0 紧急回退：旧全表 foreach（仅 UseLegacyForeach=true） ==========
            // 【旧主路径】一拍内串行尝试多条队头 → 脏快照 / 避让抢点 / 长锁
            // 【现主路径】不要走这里；见 Handle() 的 ClaimOne + layerLock
            // 文档：docs/KingKUn1.0-RmsInstructionsSchedule-Implementation.md §3.3
            _logger.LogInformation(1, "[RMS-SCH][KingKUn1.0][WARN] UseLegacyForeach=true，本拍走旧 foreach 连发");
            foreach (var instr in rmsInstructions)
            {
                if (!IsTaskHeadInstruction(instr, _rmsInstructions))
                {
                    continue;
                }

                _logger.LogInformation(1, "当前发送的小任务****" + instr.instructions_no.ToString());
                await DispatchInstructionByStatus(instr, command, cancellationToken);
            }
        }

        /// <summary>
        /// KingKUn 1.0 Step7：解析指令所属层（优先车表 current_layer，其次 start_cell 前缀）。
        /// </summary>
        private async Task<int> ResolveLayerForInstructionAsync(Rms_instructions instr)
        {
            if (instr == null)
            {
                return 0;
            }

            try
            {
                var veh = await ResolveVehicleAsync(instr.rms_no);
                if (veh != null && veh.current_layer > 0)
                {
                    return veh.current_layer;
                }
            }
            catch
            {
                // ignore
            }

            if (!string.IsNullOrEmpty(instr.start_cell) && instr.start_cell.Length >= 2
                && int.TryParse(instr.start_cell.Substring(0, 2), out var layerFromCell))
            {
                return layerFromCell;
            }

            return 0;
        }

        #region KingKUn 1.0 Step1 队头选择（从 Handle 抽出；语义与原 Where/OrderBy/min 判断一致）

        /// <summary>
        /// KingKUn 1.0 Step1：过滤可调度指令并排序。
        /// 原逻辑：status!=-1 &amp;&amp; status!=999，再按 task_no → instructions_level DESC → instructions_no。
        /// </summary>
        private static List<Rms_instructions> FilterAndOrderSchedulableInstructions(List<Rms_instructions> allInstructions)
        {
            // ========== KingKUn 1.0 Step1：原写法（注释保留） ==========
            // var rmsInstructions = _rmsInstructions.Where(a=>a.status!=-1  && a.status != 999)
            //     .OrderBy(a => a.task_no).ThenByDescending(a => a.instructions_level).ThenBy(a => a.instructions_no).ToList();
            if (allInstructions == null || allInstructions.Count == 0)
            {
                return new List<Rms_instructions>();
            }

            return allInstructions
                .Where(a => a.status != -1 && a.status != 999)
                .OrderBy(a => a.task_no)
                .ThenByDescending(a => a.instructions_level)
                .ThenBy(a => a.instructions_no)
                .ToList();
        }

        /// <summary>
        /// KingKUn 1.0 Step1：是否为该大任务号下的「队头」小指令（WMS 控制货位顺序）。
        /// 原逻辑：同 task_no 且 instructions_no 更小、且 status!=-1 的记录不存在 → 才是队头可处理。
        /// </summary>
        /// <param name="instr">当前候选指令（已在可调度列表中）</param>
        /// <param name="allInstructions">小任务全量（含 status=-1，用于判断是否还有更小号）</param>
        private static bool IsTaskHeadInstruction(Rms_instructions instr, List<Rms_instructions> allInstructions)
        {
            if (instr == null)
            {
                return false;
            }

            if (allInstructions == null || allInstructions.Count == 0)
            {
                return true;
            }

            // ========== KingKUn 1.0 Step1：原写法（注释保留） ==========
            // var min = _rmsInstructions.Where(a => a.task_no == instr.task_no && a.instructions_no < instr.instructions_no && a.status != -1 ).FirstOrDefault();
            // if (min != null) continue; // 非队头
            var earlier = allInstructions.FirstOrDefault(a =>
                a.task_no == instr.task_no
                && a.instructions_no < instr.instructions_no
                && a.status != -1);

            return earlier == null;
        }

        /// <summary>
        /// KingKUn 1.0 Step1：取出本拍所有「队头」指令（供 Step2 ClaimOne 复用）。
        /// </summary>
        private static List<Rms_instructions> GetTaskHeadInstructions(List<Rms_instructions> allInstructions)
        {
            var schedulable = FilterAndOrderSchedulableInstructions(allInstructions);
            var heads = new List<Rms_instructions>();
            foreach (var instr in schedulable)
            {
                if (IsTaskHeadInstruction(instr, allInstructions))
                {
                    heads.Add(instr);
                }
            }
            return heads;
        }

        #endregion

        #region KingKUn 1.0 Step2 ClaimOne + status 分发（仍调用原 DealInstr*，不改发送体）

        /// <summary>
        /// KingKUn 1.0 Step2：从队头集合中认领本拍唯一一条指令。
        /// 【旧】foreach 所有队头挨个 Send；【新】只取 heads[0]，一拍一条。
        /// 排序与原 foreach 首次命中一致：task_no → level DESC → instructions_no。
        /// </summary>
        private static Rms_instructions TryClaimNextInstruction(List<Rms_instructions> allInstructions)
        {
            // ========== KingKUn 1.0 Step2：等价于旧 foreach 里第一个通过 IsTaskHead 的 instr ==========
            var heads = GetTaskHeadInstructions(allInstructions);
            return heads.Count > 0 ? heads[0] : null;
        }

        /// <summary>
        /// KingKUn 1.0 Step2：按 status 分发到原处理方法（从 Handle 内 switch 抽出，ClaimOne/foreach 共用）。
        /// </summary>
        private async Task DispatchInstructionByStatus(
            Rms_instructions instr,
            RmsInstructionsScheduleCommand command,
            CancellationToken cancellationToken)
        {
            if (instr == null)
            {
                return;
            }

            // ========== KingKUn 1.0 Step2：原 Handle 内 switch（注释保留对照） ==========
            // switch (instr.status)
            // {
            //     case 0: await DealInstrWithStatus_Send(...); break;
            //     case 1: await DealInstrWithStatus_AlreadSend(...); break;
            //     case 2: ... break;
            //     ...
            // }
            switch (instr.status)
            {
                case 0:
                    await DealInstrWithStatus_Send(instr, command, cancellationToken);
                    break;
                case 1: // 已发送：超时重发等（逻辑仍在原方法）
                    await DealInstrWithStatus_AlreadSend(instr, command, cancellationToken);
                    break;
                case 2: // 车体已收到，并上报任务号
                    #region 指令发送2分钟未完成，报警 useless
                    //DateTime currentTime = DateTime.Now;
                    //TimeSpan diff = TimeSpan.Zero;
                    //if (instr.SendTime == null)
                    //{
                    //    instr.SendTime = DateTime.Now;
                    //}
                    //if (instr.SendTime != null)
                    //{
                    //    diff = (TimeSpan)(currentTime - instr.SendTime);
                    //}
                    //if (diff.TotalSeconds > 120 && instr.InstructionsLevel < RmsEnum.RmsSoftwareAlarm)
                    //{
                    //    _rmsInstructionsRep.CopyNew().AsUpdateable()
                    //               .SetColumns(a => a.InstructionsLevel == RmsEnum.RmsNotArriveEnd)
                    //               .Where(a => a.InstructionsId == instr.InstructionsId).ExecuteCommand();
                    //}
                    #endregion
                    break;
                case 3: // 执行中
                    break;
                case 5: // 执行失败
                    break;
                //case 999://完成  Kevin
                //    await DealInstrWithStatus_Finish(instr, command, cancellationToken);
                //    break;
                case 66: // 直行加直行 延迟2S发
                    //await DealInstrWithStatus_AheadandAhead(instr, command, cancellationToken);
                    break;
                default:
                    break;
            }
        }

        #endregion

        #region KingKUn 1.0 Step3 Snapshot（一次装载车/任务，Send 热路径复用；缺省回退原仓储查询）

        /// <summary>
        /// KingKUn 1.0 Step3：本拍调度只读快照（车表 + 大任务表）。
        /// </summary>
        private sealed class ScheduleSnapshot
        {
            public List<Rms_vehicles> Vehicles { get; init; } = new();
            public List<RMSTasks> Tasks { get; init; } = new();
            public DateTime LoadedAtUtc { get; init; } = DateTime.UtcNow;

            public Rms_vehicles FindVehicle(int rmsNo) =>
                Vehicles?.FirstOrDefault(v =>
                    string.Equals(v.rms_name, rmsNo.ToString(), StringComparison.OrdinalIgnoreCase));

            public List<Rms_vehicles> GetVehiclesOnLayer(int layer) =>
                Vehicles?.Where(v => v.current_layer == layer).ToList() ?? new List<Rms_vehicles>();

            public RMSTasks FindTask(long taskNo) =>
                Tasks?.FirstOrDefault(t => t.Task_no == taskNo);

            public List<RMSTasks> GetTasksByRmsNo(int rmsNo) =>
                Tasks?.Where(t => t.Rms_no == rmsNo).ToList() ?? new List<RMSTasks>();

            public List<RMSTasks> GetTasksByVehicle(Rms_vehicles veh)
            {
                if (veh == null || Tasks == null)
                {
                    return new List<RMSTasks>();
                }

                // 车表主键 rms_id / 名称 rms_name；任务表 Rms_Id / Rms_no
                return Tasks.Where(t =>
                        t.Rms_Id == veh.rms_id
                        || string.Equals(t.Rms_no.ToString(), veh.rms_name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
        }

        /// <summary>
        /// KingKUn 1.0 Step3：批量装载快照（2 次查库替代 Send 内多次点查）。
        /// </summary>
        private async Task<ScheduleSnapshot> BuildScheduleSnapshotAsync()
        {
            var vehicles = await rmsvehiclesRepository.GetRMSVehicleList() ?? new List<Rms_vehicles>();
            var tasks = await irmstaskRepository.GetTaskList() ?? new List<RMSTasks>();
            return new ScheduleSnapshot
            {
                Vehicles = vehicles,
                Tasks = tasks,
                LoadedAtUtc = DateTime.UtcNow
            };
        }

        /// <summary>
        /// KingKUn 1.0 Step3：解析大任务；快照命中则不再打 GetRMSTaskNo。
        /// </summary>
        private async Task<RMSTasks> ResolveTaskAsync(long taskNo)
        {
            if (UseLayerSnapshot && _currentSendSnapshot != null)
            {
                var hit = _currentSendSnapshot.FindTask(taskNo);
                if (hit != null)
                {
                    return hit;
                }
            }

            // ========== KingKUn 1.0 Step3：原写法回退 ==========
            // return await irmstaskRepository.GetRMSTaskNo(taskNo);
            return await irmstaskRepository.GetRMSTaskNo(taskNo);
        }

        /// <summary>
        /// KingKUn 1.0 Step3：解析车；快照命中则不再打 GetRmsVehicle。
        /// </summary>
        private async Task<Rms_vehicles> ResolveVehicleAsync(int rmsNo)
        {
            if (UseLayerSnapshot && _currentSendSnapshot != null)
            {
                var hit = _currentSendSnapshot.FindVehicle(rmsNo);
                if (hit != null)
                {
                    return hit;
                }
            }

            return await rmsvehiclesRepository.GetRmsVehicle(rmsNo);
        }

        /// <summary>
        /// KingKUn 1.0 Step3：同层车辆列表。
        /// </summary>
        private async Task<List<Rms_vehicles>> ResolveLayerVehiclesAsync(int layer)
        {
            if (UseLayerSnapshot && _currentSendSnapshot != null)
            {
                return _currentSendSnapshot.GetVehiclesOnLayer(layer);
            }

            // ========== KingKUn 1.0 Step3：原写法 ==========
            // return await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(layer);
            return await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(layer);
        }

        /// <summary>
        /// KingKUn 1.0 Step3：按车号取该车任务列表（替代循环内 GetRmsTaskFromNo）。
        /// </summary>
        private async Task<List<RMSTasks>> ResolveTasksByRmsNoAsync(int rmsNo)
        {
            if (UseLayerSnapshot && _currentSendSnapshot != null)
            {
                return _currentSendSnapshot.GetTasksByRmsNo(rmsNo);
            }

            return await irmstaskRepository.GetRmsTaskFromNo(rmsNo);
        }

        /// <summary>
        /// KingKUn 1.0 Step3：按车对象取任务列表（替代 GetRmsTask(veh)）。
        /// </summary>
        private async Task<List<RMSTasks>> ResolveTasksByVehicleAsync(Rms_vehicles veh)
        {
            if (UseLayerSnapshot && _currentSendSnapshot != null)
            {
                return _currentSendSnapshot.GetTasksByVehicle(veh);
            }

            return await irmstaskRepository.GetRmsTask(veh);
        }

        #endregion

        #region KingKUn 1.0 Step4 remark 冷却写库

        /// <summary>
        /// KingKUn 1.0 Step4：在 instr.remark 已赋新值的前提下写库；同指令同文案在冷却期内跳过 UPDATE。
        /// UseRemarkCooling=false 时行为与直接 UpdateAsyncInstructionRemark 一致。
        /// </summary>
        private async Task TryUpdateInstructionRemarkAsync(Rms_instructions instr)
        {
            if (instr == null)
            {
                return;
            }

            // ========== KingKUn 1.0 Step4：真正写库必须走仓储，禁止自调用 ==========
            if (!UseRemarkCooling)
            {
                await rmsInstructionsRepository.UpdateAsyncInstructionRemark(instr);
                return;
            }

            var key = $"{instr.instructions_no}|{instr.remark ?? string.Empty}";
            var now = DateTime.UtcNow;
            if (_remarkLastWriteUtc.TryGetValue(key, out var last)
                && (now - last).TotalSeconds < RemarkCoolingSeconds)
            {
                // 冷却中：内存 remark 已更新，跳过重复打库
                return;
            }

            await rmsInstructionsRepository.UpdateAsyncInstructionRemark(instr);
            _remarkLastWriteUtc[key] = now;

            // 防止字典无限涨：偶发清理过期项
            if (_remarkLastWriteUtc.Count > 2000)
            {
                foreach (var kv in _remarkLastWriteUtc)
                {
                    if ((now - kv.Value).TotalSeconds > RemarkCoolingSeconds * 4)
                    {
                        _remarkLastWriteUtc.TryRemove(kv.Key, out _);
                    }
                }
            }
        }

        #endregion

        #region KingKUn 1.0 Step6 Send 管线编排（分阶段可观测；业务体仍在 DealInstrWithStatus_Send，便于继续搬家）

        /// <summary>
        /// KingKUn 1.0 Step6：Send 管线阶段（与设计文档 S0–S5 / Guards→Conflict→Path→Site→Dispatch 对齐）。
        /// </summary>
        private enum SendPipelinePhase
        {
            Begin = 0,
            Guards = 1,          // 一键禁用/大任务/车态/坐标等门控
            ConflictAvoid = 2,   // 通道占位、空闲车避让
            PathAndLock = 3,     // willLock/预走/挡车/锁格
            SiteSignal = 4,      // 站台/安全门/提升机
            Dispatch = 5,        // 组包下发
            End = 9
        }

        /// <summary>
        /// KingKUn 1.0 Step6：管线上下文（后续把局部变量迁入此类即可继续拆方法）。
        /// </summary>
        private sealed class InstructionSendPipelineContext
        {
            public Rms_instructions Instr { get; init; }
            public RmsInstructionsScheduleCommand Command { get; init; }
            public CancellationToken CancellationToken { get; init; }
            public SendPipelinePhase Phase { get; set; } = SendPipelinePhase.Begin;
            public string TempRemark { get; set; } = string.Empty;
            public bool CannotGotoEndButCanTryMoveLittle { get; set; }
            public List<string> WaitOtherVeh { get; } = new();
            public StringBuilder MoveLittleMessage { get; } = new("可以考虑拆分指令。");
        }

        /// <summary>
        /// KingKUn 1.0 Step6：阶段日志（UseSendPipeline=false 时不打）。
        /// </summary>
        private void LogSendPipelinePhase(Rms_instructions instr, SendPipelinePhase phase, string detail = null)
        {
            if (!UseSendPipeline || !EnableScheduleScaffoldLog || instr == null)
            {
                return;
            }

            _logger.LogInformation(
                1,
                "[RMS-SCH][KingKUn1.0][Step6] phase={0} instrNo={1} rmsNo={2} detail={3}",
                phase,
                instr.instructions_no,
                instr.rms_no,
                detail ?? "-");
        }

        #endregion

        /// <summary>
        /// 检查是否有途中有货的情况，要考虑终点有货的情况
        /// </summary>
        public async Task CheckOtherRoute()
        {

            try
            {
                //途中有货的  
                var allInstr = await rmsInstructionsRepository.SelectByInstructionsLevel(com.RouteHaveGood);
                if (allInstr.Count() == 0)
                {
                    return;
                }

                List<PLogicAlgorithm.LockedPair> lockedRms = new();
                List<Rms_vehicles> allRms =await rmsvehiclesRepository.GetRMSVehicleList();


                foreach (var instr in allInstr)
                {
                    if (instr== null || instr.rms_no.ToString() ==null || instr.rms_no==0)
                    {
                        return;
                    }

                    var rms = allRms.Where(a => a.rms_name == instr.rms_no.ToString()).FirstOrDefault();
                    if (rms != null)
                    {
                        //大任务号查询出当前的任务
                        var task = await irmstaskRepository.GetRMSTaskNo(instr.task_no);
                        if (rms.current_cell.Substring(0, 2) == null)
                        {
                            return;
                        }
                        int startLayer = Convert.ToInt32(rms.current_cell.Substring(0, 2));


                        if (task.Error_SplitStatus ==201)
                        {
                            _logger.LogInformation(1, "CheckOtherRoute***送货途中有货方法任务不能拆分");
                            return;
                        }
                        var startCellCode = rms.current_cell;
                        var endCellCode = task.End_Cell;


                        //如果终点有货，则不能找到新的路径
                        var endCellHaveGoods = await cellCommonRepository.GetCellFromZXY(endCellCode);
                        if (endCellHaveGoods != null)
                        {
                            if (endCellHaveGoods.cell_status != 0 && endCellHaveGoods.cell_type ==1)
                            {

                              
                                var updateremark = endCellCode + "终点位置有货，无法生成路径，请人工检查。";
                                if (!string.Equals(task.remark, updateremark))
                                {
                                    task.remark = endCellCode + "终点位置有货，无法生成路径，请人工检查。";
                                    if (task.task_level < com.RmsTaskSplitError)
                                    {
                                        //任务异常
                                        task.task_level = com.RmsTaskSplitError;
                                    }
                                    await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                                }
                                
                                continue;
                            }
                        }


                        #region 调用A*算法

                        var startCell = com.GetCellFromZXY(startCellCode);
                        var endCell = com.GetCellFromZXY(endCellCode);
                        if (startCell == null)
                        {
                            task.remark = "小车当前坐标无法解析，无法生成移动路径。" + task.Start_cell;
                            if (task.task_level < com.RmsTaskSplitError)
                            {
                                //任务异常
                                task.task_level = com.RmsTaskSplitError;
                            }
                            await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                            continue;
                        }
                        if (endCell == null)
                        {
                            task.remark = "目标货位无法解析，无法生成移动路径。" + task.End_Cell;
                            if (task.task_level < com.RmsTaskSplitError)
                            {
                                //任务异常
                                task.task_level = com.RmsTaskSplitError;
                            }
                            await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                            continue;
                        }

                        //写死的地图
                        //AStarAlgorithmMapp ms = new AStarAlgorithmMapp(27, 31);
                      //  ms = new AStarAlgorithmMapp(27, 31);

                        //这里从货位表中获取节点属性，必须过滤层，只获取当前层的节点
                        var allNode = await  cellCommonRepository.GetAllCurCell(startLayer);

                        var emptyCar = false;
                        List<WCSCELL> noRmsCell = null;
                       await  astart.MakeMappNodeState(allNode, startCellCode, endCellCode, emptyCar, noRmsCell, false);
                       await astart.MakeMappNodeEdge(allNode, startCellCode, endCellCode, emptyCar);
                        //根据已经设置好的地图ms，生成AStarNode
                        astart.GeneralNodeListAndEdge();
                        Dictionary<string, int> locker=null;
                        var routeKeyNodes = astart.GetUsefulRouteNode(startCellCode, endCellCode,false, locker, out int allCount);
                        #endregion

                        if (routeKeyNodes == null)
                        {
                            var UpdateRemark = "无法从四向车当前位置" + startCellCode + "到终点" + endCellCode + "，请检查起点和终点外侧是否有货阻挡";
                            if (!string.Equals(UpdateRemark, task.remark))
                            {
                                task.remark = UpdateRemark;
                                if (task.task_level < com.RmsTaskSplitError)
                                {
                                    //任务异常
                                    task.task_level = com.RmsTaskSplitError;
                                }
                                await irmstaskRepository.UpdateAsyncTaskLevelAndReamrk(task);
                            }

                            continue;
                        }
                        else
                        {
                            //有路径可以，则删除当前任务的所有指令，

                            var deleteCurInstr = await rmsInstructionsRepository.DeleteInstructionTask(instr.task_no);

                            //StringBuilder sb = new();
                            //var taskEndCell = com.GetCellFromZXY(task.End_Cell);
                            //var groupCell = com.GetGroupCell(taskEndCell);

                            //foreach (var a in groupCell)
                            //{
                            //    sb.Append(";").Append(a.cell_code);
                            //    if (a.cell_status == 1)
                            //    {
                            //        sb.Append("有货");
                            //    }
                            //    else
                            //    {
                            //        sb.Append("无货");
                            //    }
                            //}
                            string LogMessage = instr.pallet_barcode + "路径上有货，但可以重新计算路径。" + "指令起点：" + instr.start_cell + "指令终点：" + instr.end_cell;                             ;
                            //string LogMessage = instr.pallet_barcode + "路径上有货，但可以重新计算路径。" + "指令起点：" + instr.start_cell + "指令终点：" + instr.end_cell +
                            //   sb.ToString();

                        }
                    }


                }
            }
            catch (Exception ex)
            {

                //string TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
                //string Message = ex.Message + ex.StackTrace;
                _logger.LogInformation(1, "CheckOtherRoute***送货途中有货方法异常:"+ex.Message);
                //return;
            }

        }

        //   private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1); // 初始计数和最大计数都设为1
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _taskSemaphores = new();
        /// <summary>
        /// 处理刚生成的指令 Kevin
        /// KingKUn 1.0 Step6：按管线阶段推进（Guards→Conflict→Path→Site→Dispatch），阶段可观测；方法体逻辑保持原 region 顺序
        /// </summary>
        /// <param name="instr"></param>
        private async Task DealInstrWithStatus_Send(Rms_instructions instr, RmsInstructionsScheduleCommand command,CancellationToken cancellationToken)
        {

            //Update KUn 6.0 当前任务号只让搞一次
            var instructions_noLocked = instr.instructions_no.ToString();
            var sem = _taskSemaphores.GetOrAdd(instructions_noLocked, _ => new SemaphoreSlim(1, 1));
            bool lockAcquired = false;
            //Update KUn 100.0
            string TempRemark = string.Empty;


            _logger.LogInformation(1, "DealInstrWithStatus_Send方法开始****"+ instr.instructions_no.ToString());
            bool deathLock = true;
            //  await _lock.WaitAsync(cancellationToken); // 全局锁 // 异步等待获取锁
            //如果不能走到终点，但可以去关键点
           // bool ForwardAndForward = false;


            bool cannotGotoEndButCanTryMoveLittle = false;
            List<string> waitOtherVeh = new();
            StringBuilder moveLittleMessage = new();
            moveLittleMessage.Append("可以考虑拆分指令。");

            // KingKUn 1.0 Step6：管线上下文（与下方局部变量同步使用，便于后续搬家）
            var pipelineCtx = new InstructionSendPipelineContext
            {
                Instr = instr,
                Command = command,
                CancellationToken = cancellationToken
            };

            try
            {
                //_logger.LogInformation(2,"dsbjd");

                #region  当前任务号不让阻塞
                lockAcquired = await sem.WaitAsync(0, cancellationToken);
                if (!lockAcquired)
                {
                    _logger.LogInformation(1, $"任务号{instructions_noLocked}正在处理中，丢弃本次当前任务号的车任务发送，杜绝重复执行");
                    return ;
                }
                #endregion

                // ========== KingKUn 1.0 Step3：装载本拍 Snapshot（车+任务），后续 Resolve* 优先走快照 ==========
                if (UseLayerSnapshot)
                {
                    _currentSendSnapshot = await BuildScheduleSnapshotAsync();
                    if (EnableScheduleScaffoldLog && _currentSendSnapshot != null)
                    {
                        _logger.LogInformation(
                            1,
                            "[RMS-SCH][KingKUn1.0][Step3] snapshot ready instrNo={0} vehicles={1} tasks={2}",
                            instr.instructions_no,
                            _currentSendSnapshot.Vehicles?.Count ?? 0,
                            _currentSendSnapshot.Tasks?.Count ?? 0);
                    }
                }
                else
                {
                    _currentSendSnapshot = null;
                }

                // ========== KingKUn 1.0 Step6：管线开始 ==========
                LogSendPipelinePhase(instr, SendPipelinePhase.Begin, "snapshot ready");
                LogSendPipelinePhase(instr, SendPipelinePhase.Guards, "time/disable/task/vehicle");


                #region 新增时间控制 Update KUn 4.0 
                if (instr.LastHandleTime is { } && (DateTime.Now - DateTime.Parse(instr.LastHandleTime)).TotalMilliseconds < 300)
                {
                    return;
                }
                instr.LastHandleTime = DateTime.Now.ToString();
                await rmsInstructionsRepository.updateInslastTime(instr);
                #endregion




                #region 一键禁用/一键恢复


                #region   1.判断字典中有没有当前配置项 
                //一键禁用     1：所有小车禁用，不发送指令；0：所有小车恢复，可以发送指令
                //var oneKeyParking = com.GetDictValue("一键禁用");
                var oneKeyParking = await dictDataRepRepository.GetDictionaryValue("一键禁用");

                if (string.IsNullOrEmpty(oneKeyParking))
                {
                    var updateReamrk = "数据字典的四向车常用设置中缺少配置项：一键禁用";
                    if (!string.Equals(updateReamrk, instr.remark))
                    {
                        instr.remark = updateReamrk;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;
                }
                #endregion

                #region  2.字典中有当前配置项
                else
                {
                    //  1：所有小车禁用，不发送指令；0：所有小车恢复，可以发送指令
                    if (oneKeyParking == "1")
                    {
                        var updateReamrk = "已开启一键禁用，恢复运行，请去四向车管理界面";
                        if (!string.Equals(updateReamrk, instr.remark))
                        {
                            instr.remark = updateReamrk;
                            await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        }

                        return;
                    }
                }
                #endregion


                #endregion




                #region Update KUn 4.0 当前一组任务存在更小的不能执行
                var allInsTask = await rmsInstructionsRepository.GetRMSInstructionsByTaskNo(instr.task_no);
                int intMin = 0;
                foreach (var itemallInsTask in allInsTask)
                {
                    if (intMin == 0)
                    {
                        intMin = itemallInsTask.instructions_no;

                    }
                    if (itemallInsTask.instructions_no < intMin)
                    {
                        intMin = itemallInsTask.instructions_no;
                    }
                }
                if (intMin < instr.instructions_no)
                {
                    return;
                }

                #endregion


                #region  常规检测 发送的时候检查下大任务对应的状态  

                #region   1.检查当前的大任务是否还存在 

                // ========== KingKUn 1.0 Step3：原写法 ==========
                // var rmsTasks = await irmstaskRepository.GetRMSTaskNo(instr.task_no);
                var rmsTasks = await ResolveTaskAsync(instr.task_no);

                if (rmsTasks == null)
                {


                    if ((instr.task_kind == 4|| instr.task_kind == 2) && instr.device_command_index >= 3)
                    {
                        await rmsInstructionsRepository.DeleteInstructionTaskByInstructionNo(instr.instructions_no);
                        return;
                    }

                    var updateRemark = $"{instr.task_no}找不到四向车任务，人工确认进行确认删除";
                    if (!string.Equals(updateRemark, instr.remark))
                    {
                        //instr.status = 999;
                        instr.remark = updateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;
                }



                #endregion

                #region  2.任务状态 大于 600 以上的 任务 非正常任务 都不能发送

                if (rmsTasks.status >= 600)
                {
                    var updateRemark = $"{rmsTasks.Task_no}变更车辆中，不能发送";
                    if (!string.Equals(updateRemark, instr.remark))
                    {
                        instr.remark = updateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;
                }
                #endregion

                #region  3.当前车步骤是 3  和 4 时候 自己的其他指令不能发送  需要等自己完事
                //是避让任务时候判断
                if (instr.CommandType == 100)
                {
                    //查下有没有除了自己大任务状态是3或者4的任务存在  有任务不发送
                    //var cm = await irmstaskRepository.GetTaskExceptSelf(instr.rms_no, instr.task_no);
                    var cm = await rmsInstructionsRepository.GetTaskComand34(instr.instructions_no, instr.rms_no);
                    if (cm?.Any() == true)
                    {
                        var UpdateReamrk = "当前车正在送货或者取货，不能发送,对应任务号:" + cm.FirstOrDefault().task_no.ToString();
                        if (!string.Equals(UpdateReamrk, instr.remark))
                        {
                            instr.remark = UpdateReamrk;
                            await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        }

                        return;
                    }
                }

                #endregion

                #region   4.查询当前四向车 表里有没有 
                // ========== KingKUn 1.0 Step3：原写法 ==========
                // Rms_vehicles rmsVehicle = await rmsvehiclesRepository.GetRmsVehicle(instr.rms_no);
                Rms_vehicles rmsVehicle = await ResolveVehicleAsync(instr.rms_no);

                if (rmsVehicle == null)
                {
                    var updateRemark = $"{instr.rms_no}车表中没有当前编号的车";
                    if (!string.Equals(updateRemark, instr.remark))
                    {
                        instr.remark = updateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;
                }
                #endregion

                #region  安全区域判断
                string sArea = "19001";
                var v_MainList = await v_DeviceMainRepository.GetVDevices(sArea);
                if (v_MainList is { })
                {
                    var strAreaData = v_MainList.FirstOrDefault().Data;
                    int value = strAreaData.Value<int>($"layer{rmsTasks.Start_Z}");
                    if (value != 0)
                    {
                        var resSafe = await com.CheckVehicelSafetyArea(rmsTasks.Start_Z, value, instr.start_cell, instr.end_cell, rmsVehicle.current_cell);
                        if (resSafe)
                        {
                            var updateRemark = $"{instr.rms_no}当前车对应安全区域安全门打开";
                            if (!string.Equals(updateRemark, instr.remark))
                            {
                                instr.remark = updateRemark;
                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            }

                            return;
                        }

                    }
                }

                #endregion


                #region   5.小车是否运行   直行 + 直行 不进行判断
                // ---------------------------------------------------------------------------
                // KingKUn 1.0 Step8.1：运动门控统一 ResolveMotionStatus（本 Send 内后续复用 motionStatus）
                // 【旧】仅 cGetInfo；后续仍读 devinfo.MotionStatus → 与热态不一致
                // 【新】优先 RuntimeStore；本拍后续蠕动/清锁判断同用 motionStatus
                // ---------------------------------------------------------------------------
                var devinfo = cGetInfo.GetDeviceInfo(rmsVehicle.rms_id);
                int motionStatus = UseVehicleRuntimeStore
                    ? vehicleRuntimeStore.ResolveMotionStatus(rmsVehicle.rms_id, devinfo?.MotionStatus ?? 0)
                    : (devinfo?.MotionStatus ?? 0);
                if (EnableScheduleScaffoldLog && UseVehicleRuntimeStore
                    && vehicleRuntimeStore.TryGetFresh(rmsVehicle.rms_id, out var runtimeSnap))
                {
                    _logger.LogInformation(
                        1,
                        "[RMS-SCH][KingKUn1.0][Step8.1] MotionGate from RuntimeStore rms={0} motion={1} cell={2}",
                        rmsVehicle.rms_id,
                        motionStatus,
                        runtimeSnap.CellCode);
                }

                //顶升状态不正常
                if (motionStatus == 1 && (string.Equals(instr.Cache_locked_cell, "-") && string.Equals(instr.Cache_end_cell, "-")))//(string.IsNullOrEmpty(instr.Cache_locked_cell) && string.IsNullOrEmpty(instr.Cache_end_cell))
                {
                    var UpdateRemark = "四向车正在移动，上一个作业未完成，不能发送新的任务";
                    if (!string.Equals(UpdateRemark, instr.remark))
                    {
                        instr.remark = UpdateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;
                }
                #endregion


                #region  6. 检查四向车状态  充电结束 
                if (string.Equals(instr.Cache_locked_cell, "-") && string.Equals(instr.Cache_end_cell, "-"))//string.IsNullOrEmpty(instr.Cache_locked_cell) && string.IsNullOrEmpty(instr.Cache_end_cell)
                {
                    //检查四向车，连接状态，自动，情况
                    string err = string.Empty;

                    var useful = await com.CheckRmsAutoUseful(rmsVehicle.rms_name, serviceProvider);
                    if (useful == false)
                    {
                        string newRemark = $"{rmsVehicle.rms_name}发送任务时候车连接状态异常";
                        if (!string.Equals(newRemark, instr.remark))
                        {
                            await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                        }

                        return;
                    }

                }
                #endregion

                #region  7. 判断WCS_DEVICE 表里有没有当前设备
                WCSDEVICE rmsDevice = await devieRepository.GetWCSDevice(Convert.ToInt32(rmsVehicle.rms_id));

                if (rmsDevice == null)
                {
                    string newRemark = "WCS_DEVICE表找不到四向车设备";
                    if (!string.Equals(newRemark, instr.remark))
                    {
                        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                    }
                    return;
                }
                #endregion

                #region  8.校验起点终点  并且校验坐标


                #region 旧代码
                //var startCell = com.GetCellFromZXY(instr.start_cell);
                //if (startCell == null)
                //{
                //    string newRemark = "起点坐标未找到";
                //    if (!string.Equals(newRemark, instr.remark))
                //    {
                //        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                //    }

                //    return;
                //}
                //var endCell = com.GetCellFromZXY(instr.end_cell);
                //if (endCell == null)
                //{
                //    string newRemark = "终点坐标未找到";
                //    if (!string.Equals(newRemark, instr.remark))
                //    {
                //        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                //    }
                //    return;
                //}
                //if (startCell.cell_code_rms == null || startCell.cell_code_rms.Length <= 0)
                //{
                //    string newRemark = $"{(startCell.cell_code_rms ?? "空")}起点坐标二维码不合法";
                //    if (!string.Equals(newRemark, instr.remark))
                //    {
                //        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                //    }
                //    return;
                //}
                //if (endCell.cell_code_rms == null || endCell.cell_code_rms.Length <= 0)
                //{
                //    string newRemark = $"{(endCell.cell_code_rms ?? "空")}终点坐标二维码不合法";

                //    if (!string.Equals(newRemark, instr.remark))
                //    {
                //        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                //    }
                //    return;
                //}
                #endregion
                var startCell = com.GetCellFromZXY(instr.start_cell);
                if (startCell is null || string.IsNullOrEmpty(startCell.cell_code_rms))
                {
                    var newRemark = startCell is null
                        ? "起点坐标未找到"
                        : $"{startCell.cell_code_rms ?? "空"}起点坐标二维码不合法";

                    if (instr.remark != newRemark)
                        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                    return;
                }

                var endCell = com.GetCellFromZXY(instr.end_cell);
                if (endCell is null || string.IsNullOrEmpty(endCell.cell_code_rms))
                {
                    var newRemark = endCell is null
                        ? "终点坐标未找到"
                        : $"{endCell.cell_code_rms ?? "空"}终点坐标二维码不合法";

                    if (instr.remark != newRemark)
                        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                    return;
                }




                #endregion

                #region    9.当前车有避让任务 先执行避让任务
                //取出 条码和四向车编号一样的任务  任务号不等于自己的 
                var _rmsBrTask = await irmstaskRepository.GetRMSTaskAlreadyHaveAviod(instr.rms_no.ToString());
                var rmsBrTask = _rmsBrTask.AsQueryable().Where(a => a.Rms_no == instr.rms_no && a.Task_no != instr.task_no).Count();// && a.Relative_task_no ==-1
                if (rmsBrTask > 0 && instr.CommandType < 90 && instr.CommandType != 5)
                {
                    //string newRemark = instr.rms_no + "有避让任务，要先执行避让任务";
                    string newRemark = $"{instr.rms_no}有避让任务，要先执行避让任务"; ;

                    if (!string.Equals(newRemark, instr.remark))
                    {
                        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                    }


                    return;
                }

                #endregion

                var fz = startCell.f_z;

                #region   10.不在同一直线上 删掉
                if (startCell.f_x != endCell.f_x && startCell.f_y != endCell.f_y)
                {
                    instr.status = 900;
                    instr.remark = "起点和终点不在一条直线上，自动删除";
                    //这种任务提示 但是不自动删除
                    await rmsInstructionsRepository.UpdateRmsInstrRemakAndStatus(instr, instr.remark, instr.status);
                    string Message = instr.instructions_no + "起点和终点不在一条直线上，自动删除";
                    _logger.LogInformation("DealInstrWithStatus_Send****发送任务拆分的线段不在一个直线****" + Message);
                    return;
                }
                #endregion

                var taskEndCell = com.GetCellFromZXY(rmsTasks.End_Cell);
                var taskStartCell = com.GetCellFromZXY(rmsTasks.Start_cell);

                #region  新增校验 Update KUn 3.0
                //if (instr.CommandType == (int)TaskMainType.Out)
                //{
                //    var liftNumber = taskEndCell.MappingStation;
                //    if (liftNumber is { })
                //    {
                //        //判断当前提升机背锁定没有
                //       var lockedLift =  await rmsChangeLayer.selectSingleCLockedLift(Convert.ToInt32(liftNumber));
                //        if (lockedLift is { })
                //        {
                //            var updateRemark = "当前出库提升机正在换层，等待执行完成";
                //            if (!string.Equals(updateRemark, instr.remark))
                //            {
                //                instr.remark = updateRemark;
                //                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                //            }
                //            return;
                //        }
                //    }
                //}

                if (instr.CommandType == (int)TaskMainType.Out && int.TryParse(taskEndCell.MappingStation, out var liftNo) && await rmsChangeLayer.selectSingleCLockedLift(liftNo) is { })
                {
                    var updateRemark = "当前出库提升机正在换层，等待执行完成";
                    if (!string.Equals(updateRemark, instr.remark))
                    {
                        instr.remark = updateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }
                    return;
                }

                #endregion


                #region  11.车当前坐标和起点坐标不一致  （订阅方法异步更新数据库慢的情况）    可以后面优化  2 和 4 自动重新重置任务 ，回滚对应的步骤！！！！
                //直行 + 直行不检测
                if (string.Equals(instr.Cache_locked_cell, "-") && string.Equals(instr.Cache_end_cell, "-"))//string.IsNullOrEmpty(instr.Cache_locked_cell) && string.IsNullOrEmpty(instr.Cache_end_cell)
                {
                    //string ChangeLayer = "02-04;02-27;30-15;30-04";
                    string ChangeLayer = com.GetDictValue("ChangeLayer");
                    string current_cell = rmsVehicle.current_cell;
                    if (ChangeLayer.Contains(rmsVehicle.current_cell.Substring(3)))
                    {
                        //current_cell = task.Start_cell.Substring(0,2)+rmsVehicles.current_cell;
                        string startPrefix = instr.start_cell.Substring(0, 2);
                        current_cell = $"{startPrefix:D2}-{rmsVehicle.current_cell.Substring(3)}";
                    }
                    if (instr.start_cell != current_cell)//instr.start_cell != rmsVehicle.current_cell
                    {
                        //发现当前车时时位置和任务起点位置不一致
                        if (rmsTasks.status == 3 || rmsTasks.status == 1)
                        {
                            //重复！！！！ 
                            //string newRemark1 = $"{instr.rms_no}搬运任务车坐标与起点货位不相同，重新计算";
                            //if (!string.Equals(newRemark1, instr.remark))
                            //{
                            //    await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark1);
                            //}
                            await rmsInstructionsRepository.DeleteInstructionTask(instr.task_no);
                            //Update KUn 4.0 不同层避让任务删除
                            if (rmsTasks.task_kind == 100)
                            {
                                await irmstaskRepository.DeleteRmsTaskByTaskNo(instr.task_no);

                            }

                            return;
                        }

                        //2和4的情况 （可以补充思路  自动重新取 和 自动重新送） ？？？？？？？？？？
                        string newRemark = $"{instr.rms_no}取送任务待确认原因起点坐标和当前坐标不一致，不能发送";
                        if (!string.Equals(newRemark, instr.remark))
                        {
                            await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark);
                        }

                        return;
                    }
                }
                #endregion

                #endregion

                #region     1.判断任务数量  小于等于2检测要去终点位置   needCheckStartOrEndHaveCar
                bool needCheckStartOrEndHaveCar = false;
                bool needCheckStartOrEndHaveCar1 = false;
                var _count = await rmsInstructionsRepository.SelectByTaskNo(instr.task_no);
                var count = _count.Count();
                if (count <= 3)
                {
                    needCheckStartOrEndHaveCar = true;
                }
                var insStart = instr.start_cell.Substring(6).ToString();
                var insEnd = instr.end_cell.Substring(6).ToString();
                //&& (Convert.ToInt32(insStart)>19 && Convert.ToInt32(insEnd) <19
                if (count <5 && rmsTasks.task_kind ==1&& count > 3)
                {
                    if (rmsTasks.status ==1 && (Convert.ToInt32(insStart) > 19))
                    {
                        needCheckStartOrEndHaveCar1 =true;
                    }
                }
                #endregion



                #region 所有充电位置   充电任务 起点终点一样 直接完成
                //Update KUn 2.0 
                //string strAllCharingStation = "01-02-18;02-02-18;03-02-18;04-02-18";
                string strAllCharingStation = com.GetDictValue("AllChargingPositions");
                if (strAllCharingStation.Contains(instr.start_cell) && strAllCharingStation.Contains(instr.end_cell) && instr.CommandType == 99)
                {
                    if (instr.start_cell == instr.end_cell)
                    {
                        await rmsInstructionsRepository.UpdateAsyncInstructionStatus(999, instr.task_no, instr.status);
                        return;
                    }

                }
                #endregion



                #region  LJ3过安全门的判断  新增 Update KUn 3.0 LJ3
                var SafetyDoorPoint = com.GetDictValue("安全门站台");
                var safety = SafetyDoorPoint.Split(';',StringSplitOptions.RemoveEmptyEntries);
                var locked = instr.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries);
                var commonPoints = safety.Intersect(locked).ToList();
                //int SafetyCount = safety.Intersect(locked).Count();
                //bool ok = SafetyCount == 2;
                bool ok = commonPoints.Count == 2;
                var a = instr.start_cell[3..5];
                bool b = true;
                //if (ok && commonPoints.Contains(instr.end_cell))
                //{
                //    b = false;
                //}
                if ("6,16,25,35,06".Contains(instr.start_cell[3..5]) && "6,16,25,35,06".Contains(instr.end_cell[3..5]) && ok && b)
                {
                    string splitNode = string.Empty;
                    //Update KUn 4.0  BUg commonPoints.Contains(instr.end_cell) 车道门前还拆分个自己到自己
                    if (instr.ifPassDoor == "off")//&& !commonPoints.Contains(instr.end_cell)
                    {
                        #region 注释
                        //string point1 = commonPoints[0];
                        //string point2 = commonPoints[1];
                        //int intStartY = Convert.ToInt32(instr.start_cell[6..]);
                        //int intEndY = Convert.ToInt32(instr.end_cell[6..]);
                        //if (intStartY < intEndY)
                        //{
                        //    int intCom1Y = Convert.ToInt32(point1.Substring(6));
                        //    int intCom2Y = Convert.ToInt32(point2.Substring(6));
                        //    if (intCom1Y < intCom2Y)
                        //    {
                        //        splitNode = point1;
                        //    }
                        //    else
                        //    {
                        //        splitNode = point2;
                        //    }
                        //}
                        //else
                        //{
                        //    int intCom1Y = Convert.ToInt32(point1.Substring(6));
                        //    int intCom2Y = Convert.ToInt32(point2.Substring(6));
                        //    if (intCom1Y < intCom2Y)
                        //    {
                        //        splitNode = point2;
                        //    }
                        //    else
                        //    {
                        //        splitNode = point1;
                        //    }
                        //}
                        #endregion

                        string cell0 = "";
                        string cell1 = "";
                        string cell1Temp = "";
                        int intCheack1 = 0;
                        int intCheack2 = 0;
                        if (Convert.ToInt32(commonPoints[0][6..]) > Convert.ToInt32(commonPoints[1][6..]))
                        {
                            intCheack1 = Convert.ToInt32(commonPoints[1][6..]);
                            intCheack2 = Convert.ToInt32(commonPoints[0][6..]);
                            cell0 = commonPoints[1];
                            cell1 = commonPoints[0];
                        }
                        else
                        {
                            intCheack1 = Convert.ToInt32(commonPoints[0][6..]);
                            intCheack2 = Convert.ToInt32(commonPoints[1][6..]);
                            cell0 = commonPoints[0];
                            cell1 = commonPoints[1];
                        }
                        if (Convert.ToInt32(instr.start_cell[6..]) < Convert.ToInt32(instr.end_cell[6..]))
                        {
                            cell1Temp = cell0;
                        }
                        else
                        {
                            cell1Temp = cell1;
                        }

                        if (cell1Temp != instr.end_cell)
                        {
                            int startY = Convert.ToInt32(instr.start_cell[6..]);
                            int endY = Convert.ToInt32(instr.end_cell[6..]);
                            //int y1 = Convert.ToInt32(commonPoints[0][6..]);
                            //int y2 = Convert.ToInt32(commonPoints[1][6..]);
                            int y1 = intCheack1;
                            int y2 = intCheack2;

                            //splitNode = startY < endY ^ y1 < y2 ? commonPoints[1] : commonPoints[0];
                            splitNode = startY < endY ^ y1 < y2 ? cell1 : cell0;

                            _logger.LogInformation(1, "安全门拆分的点" + splitNode);

                            if (!string.IsNullOrWhiteSpace(splitNode) && instr.start_cell != splitNode)
                            {
                                var TempNext1 = await com.GetNextInstr(instr, serviceProvider);
                                var next1 = TempNext1;

                                var updateRe = await preProcessing.SplitInstructionOriginSafetyDoor(instr, splitNode, instr.locked_cell, next1?.locked_cell);
                                if (updateRe)
                                {
                                    return;
                                }
                            }
                            else if (instr.start_cell == splitNode)
                            {
                                await rmsInstructionsRepository.UpdateDoorFlag(instr.instructions_no, "on");
                                return;
                            }

                            //    //防御性编程
                            //    var updateReamrk = "过安全门任务异常，无法拆分";
                            //if (!string.Equals(updateReamrk, instr.remark))
                            //{
                            //    instr.remark = updateReamrk;
                            //    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            //}
                            return;
                        }

                    }
                }

                #endregion


                // ========== KingKUn 1.0 Step6：Guards 结束 → ConflictAvoid（通道/站台撵车/避让） ==========
                LogSendPipelinePhase(instr, SendPipelinePhase.ConflictAvoid, "channel/station/idle evade");

                // 所有车信息
                // ========== KingKUn 1.0 Step3：原写法 ==========
                // var allRms = await rmsvehiclesRepository.GetRMSVehicleList();
                var allRms = (UseLayerSnapshot && _currentSendSnapshot != null)
                    ? _currentSendSnapshot.Vehicles
                    : await rmsvehiclesRepository.GetRMSVehicleList();


                #region    2. 终点通道 站台 无任务占位 撵走
                if (instr.device_command_index < 3)//&& needCheckStartOrEndHaveCar
                {
                    #region  1.检测的货位信息 根据步骤确定起点终点 
                    WCSCELL checkCell = null;

                    if (rmsTasks.status == 1 || rmsTasks.status == 2)
                    {
                        checkCell = com.GetCellFromZXY(rmsTasks.Start_cell);
                    }

                    if (rmsTasks.status == 3)
                    {
                        checkCell = com.GetCellFromZXY(rmsTasks.End_Cell);
                    }

                    #endregion

                    if (checkCell is not null)
                    {
                        string checkCellCode = checkCell.cell_code;
                        if (checkCell.cell_type == 1)
                        {
                            var sameGroupCells = com.allCell.Where(a => a.group_cell == checkCell.group_cell && a.cell_code != checkCell.cell_code).Select(a => a.cell_code).Distinct();
                            foreach (var c in sameGroupCells)
                            {
                                checkCellCode += ";" + c;
                            }

                            #region     1.空闲车在车要去的通道内 撵走当前通道的车   IdleRmsEvasionTask
                            //1.通过车表判断当前车位置中有没有当前车在当前货位组
                            var blockCar = allRms.AsQueryable().Where(a => checkCellCode.Contains(a.current_cell)).Select(a => a.rms_name);
                            if (blockCar?.Any() == true)
                            {
                                foreach (var item in blockCar)
                                {
                                    //排除自己
                                    if (instr.rms_no == Convert.ToInt32(item))
                                    {
                                        continue;
                                    }
                                    //判断当前车有无任务  没有任务 生成避让任务
                                    var otherRmsHaveTaskCount = (await irmstaskRepository.GetCurrentVehicleTask(Convert.ToInt32(item))).Count();
                                    if (otherRmsHaveTaskCount == 0)
                                    {
                                        //var re = await biRang.IdleRmsEvasionTask(rmsTasks, item);
                                        //Update  KUn 5.0 升级空闲避让点
                                        var re = await biRang.IdleRmsEvasionTask(rmsTasks, item,instr.start_cell,instr.end_cell,instr.locked_cell);
                                        if (re)
                                        {
                                            //Update KUn 4.0  Bug
                                            var UpdateRemark = "终点货位组有其他车辆，车号：" + item + "。起点或终点有其他车辆" + item + "。检查的位置：" + (checkCellCode?.Length > 20 ? checkCellCode[..20] : checkCellCode ?? "");
                                            if (!string.Equals(instr.remark, UpdateRemark))
                                            {
                                                instr.remark = UpdateRemark;
                                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                _logger.LogInformation(1, "DealInstrWithStatus_Send****发送任务时终点道路被阻挡1:" + item + "被动生成避让任务。阻挡了任务" + instr.pallet_barcode + "起点：" + instr.start_cell + "-终点：" + instr.end_cell);
                                            }

                                            return;
                                        }
                                        else
                                        {


                                            var UpdateRemark = "终点货位组有其他车辆，车号：" + item + "。起点或终点有其他车辆" + item + "。检查的位置：" + checkCellCode[..];
                                            if (!(instr.remark?.Contains(UpdateRemark) ?? false))
                                            {
                                                instr.remark += UpdateRemark;
                                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                _logger.LogInformation(1, "DealInstrWithStatus_Send****发送任务时终点道路被阻挡 生成避让任务失败2:" + item + "位置：" + item + "无法避让2。阻挡了任务" + instr.pallet_barcode + "起点：" + instr.start_cell + "-终点：" + instr.end_cell);
                                            }

                                            //双向向死的情况  只有充电任务 发现只有充电口这样
                                            //var ForciblyEvading = await biRang.BidirectionalDeath(rmsTasks, item);
                                            //Update KUn 5.0
                                            var ForciblyEvading = await biRang.BidirectionalDeath(rmsTasks, item,instr.start_cell,instr.end_cell,instr.locked_cell);

                                            if (ForciblyEvading)
                                            {

                                                _logger.LogInformation(1, "DealInstrWithStatus_Send****发送任务时终点道路被阻挡 生成强行避让任务:" + item + "位置：" + item + "无法避让2。阻挡了任务" + instr.pallet_barcode + "起点：" + instr.start_cell + "-终点：" + instr.end_cell);
                                            }


                                            return;
                                        }
                                    }
                                    else
                                    {

                                        //update KUn  2.0
                                        //if (instr.CommandType !=1)
                                        //{
                                        var UpdateRemark = "终点货位组有其他车辆，车号：" + item + "。起点或终点有其他车辆" + item + "。检查的位置：" + (checkCellCode?.Length > 20 ? checkCellCode[..20] : checkCellCode ?? "");
                                        if (!(instr.remark?.Contains(UpdateRemark) ?? false))
                                        {
                                            instr.remark += UpdateRemark;
                                            await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                            _logger.LogInformation(1, "DealInstrWithStatus_Send****终点货位有车请等待:" + item + "位置：" + item + "无法避让2。阻挡了任务" + instr.pallet_barcode + "起点：" + instr.start_cell + "-终点：" + instr.end_cell);
                                        }
                                        return;
                                        //}

                                    }

                                    //instr.remark += "其他车辆无法避让。";
                                    //await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    //return;
                                }
                            }
                            #endregion

                        }
                        else
                        {
                            #region  避让终点是道路的  判断有无避让任务  无避让任务生成避让任务   有没有车
                            //终点是道路的
                            //当前避让终点位置有没有当前车  
                            var endCellHaveOtherRms = allRms.Where(a => checkCellCode.Contains(a.current_cell) && a.rms_name != instr.rms_no.ToString()).ToList();
                            //当前终点有车
                            if (endCellHaveOtherRms is not null)
                            {
                                foreach (var endCellHaveOtherRmsCF in endCellHaveOtherRms)
                                {
                                    //instr.remark = "路径终点有其他车，车号：" + endCellHaveOtherRmsCF.rms_name + "。起点或终点有其他车辆" + endCellHaveOtherRmsCF.rms_name + ",等待该车辆避让或离开。" + "检查的位置：" + checkCellCode;
                                    //await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    //过滤自己
                                    if (endCellHaveOtherRmsCF.rms_id == instr.rms_no)
                                    {
                                        continue;
                                    }

                                    //终点占位置车有没有避让任务
                                    var _rmsTaskRep = await irmstaskRepository.GetCurrentVehicleTask(endCellHaveOtherRmsCF.rms_id);
                                    var otherRmsHaveTaskCount = _rmsTaskRep.Where(a => a.pallet_barcode == a.Rms_Id.ToString()).Count();//.AsQueryable()


                                    #region  IdleRmsEvasionTask 空车避让部分
                                    if (otherRmsHaveTaskCount == 0 && _rmsTaskRep.Count() == 0)
                                    {
                                        //var re = await biRang.IdleRmsEvasionTask(rmsTasks, endCellHaveOtherRmsCF.rms_name);
                                        //Update  KUn 5.0 升级版本避让
                                        var re = await biRang.IdleRmsEvasionTask(rmsTasks, endCellHaveOtherRmsCF.rms_name,instr.start_cell,instr.end_cell,instr.locked_cell);
                                        if (re)
                                        {
                                            var updateReamrk = "路径终点有其他车，车号：" + endCellHaveOtherRmsCF.rms_name + "。起点或终点有其他车辆" + endCellHaveOtherRmsCF.rms_name + ",等待该车辆避让或离开。" + "检查的位置：" + (checkCellCode?.Length > 20 ? checkCellCode[..20] : checkCellCode ?? "");
                                            if (!string.Equals(updateReamrk, instr.remark))
                                            {
                                                instr.remark = updateReamrk;
                                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                _logger.LogInformation("发送任务时终点道路被阻挡:" + endCellHaveOtherRmsCF.rms_name + "被动生成避让任务。阻挡了任务" + instr.pallet_barcode + "起点：" + instr.start_cell + "-终点：" + instr.end_cell);
                                            }

                                            return;
                                        }
                                        else
                                        {
                                            var updateReamrk = "路径上有其他车辆，车号：" + endCellHaveOtherRmsCF.rms_name + "。起点或终点有其他车辆" + endCellHaveOtherRmsCF.rms_name + ",等待该车辆避让或离开。" + "检查的位置：" + (checkCellCode?.Length > 20 ? checkCellCode[..20] : checkCellCode ?? "");
                                            if (!string.Equals(updateReamrk, instr.remark))
                                            {
                                                instr.remark = updateReamrk;
                                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                _logger.LogInformation("发送任务时终点道路被阻挡 生成避让任务失败:" + endCellHaveOtherRmsCF.rms_name + "位置：" + endCellHaveOtherRmsCF.current_cell + "无法避让1。阻挡了任务" + instr.pallet_barcode + "起点：" + instr.start_cell + "-终点：" + instr.end_cell);
                                            }
                                            //instr.remark = "路径上有其他车辆，车号：" + endCellHaveOtherRmsCF.rms_name + "。起点或终点有其他车辆" + endCellHaveOtherRmsCF.rms_name + ",等待该车辆避让或离开。" + "检查的位置：" + checkCellCode;
                                            //instr.remark += "其他车辆无法避让。";
                                            return;
                                        }
                                    }

                                    #endregion
                                }

                            }
                            #endregion
                        }
                    }
                }
                #endregion

                #region  2.同组货位，执行顺序的判断， 控制执行任务的先后顺序，即便是WMS没安顺序下  RCS也能按顺序执行 安通道算的
                if (instr.device_command_index < 3)
                {
                    bool allow = true;
                    if (instr.CommandType > 90 && rmsTasks.status == 1)
                    {
                        allow = false;
                    }
                    if (allow)
                    {
                        var checkRe = await com.CheckCurRmsTaskABBARmsTask(rmsTasks, serviceProvider);
                        if (string.IsNullOrEmpty(checkRe) == false)
                        {
                            // 1,3 

                            if (!string.Equals(instr.remark, checkRe))
                            {
                                instr.remark = checkRe;
                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            }


                            if (instr.CommandType == 1)
                            {
                                #region   去小黑屋，车带货去等，任务是车当前位置到终点  等待区等待  
                                //1.一个入库   另一个出库    2.连续2 个入库这种情况
                                if (checkRe.Contains("当前任务去小黑屋") == true)
                                {
                                    //思路： 1.找出可以去避让的货位  传入参数对应层  在数据库中配置
                                    //2.删除当前大任务对应的所有小任务  
                                    //3.插入带货避让任务  就是去等待位置等待
                                    //4.更新避让次数 累加 没用不写先

                                    //当前车有没有避让任务无避让任务才生成去小黑屋任务  生成避让任务后 
                                    var avoidtask = await irmstaskRepository.GetRmsAvoidTaskByVheNO(rmsVehicle.rms_id);
                                    if (avoidtask?.Any() == false)
                                    {
                                        //当前车对应的货位信息
                                        //生成去小黑屋任务
                                        var xiaoheiwuCell = await checkABBA.GetXiaoheiwuCellCode(fz, rmsVehicle.current_cell);//rmsTasks,
                                        if (xiaoheiwuCell != null)
                                        {
                                            var xiaoheiwuRealCell = com.GetCellFromZXY(xiaoheiwuCell);
                                            var rmsCell = com.GetCellFromZXY(rmsVehicle.current_cell);

                                            var bean = new RMSTasks
                                            {
                                                Task_no = await com.GetRmsTaskNo(serviceProvider),
                                                Relative_task_no = -1,
                                                Start_Device = xiaoheiwuRealCell.lane_way,
                                                End_Device = xiaoheiwuRealCell.lane_way,
                                                Start_cell = xiaoheiwuRealCell.cell_code,
                                                Current_Cell = "0",
                                                End_Cell = xiaoheiwuRealCell.cell_code,
                                                Rms_Id = rmsVehicle.rms_id,
                                                Rms_no = rmsVehicle.rms_id,
                                                pallet_barcode = rmsVehicle.rms_id.ToString(),
                                                status = 3,
                                                origin_pallet_barcode = instr.pallet_barcode,
                                                deal_flag = 0,
                                                task_level = 30,
                                                remark = "带货去小黑屋等待",
                                                task_kind = 100,
                                                br_back = 0,
                                                create_time = DateTime.Now,
                                                Start_Z = fz,
                                                End_Z = fz,
                                                Error_SplitStatus = 0
                                            };


                                            //删除当前大任务对应的所有小任务  插入新任务

                                            await rmsInstructionsRepository.DeleteInstructionTask(rmsTasks.Task_no);

                                            await irmstaskRepository.RMSInsertNewTask(bean);

                                            int brCount = 0;
                                            if (rmsTasks.br_back != null)
                                            {
                                                brCount = (int)rmsTasks.br_back;
                                            }
                                            brCount++;
                                            rmsTasks.br_back = brCount;
                                            await irmstaskRepository.UpdateBrBackCount(rmsTasks);
                                        }

                                    }
                                    return;
                                }
                                #endregion
                            }

                            return;
                        }
                    }

                }

                #endregion

                #region  3.小车发送任务时候需要判断当前途径的货格数如果超过20个，取出第20个节点先发送  提前修改下终点位置 并且 将终点位置存储在缓存终点  cache 和锁定的货位 locked_cell OK

                //超过20个格子的截取发送，  这种第一次发送不判断next        当前任务终点等于 下一段任务的起点才判断 next

                //任务发送成功后第一段变成 66   小任务号也更新成最新的，电气只报最新的第二段的完成

                ///1.逻辑是先截取一定长度,让当前任务变短,2.截取变短之后进行发送  3.发送后关注BufCommandState,  这个值更新   变为2的时候，根据  BufCommandID 更新 小任务
                ///小任务是直行+直行的 就更新后续值到当前值  同时更新任务状态
                #region  旧代码  第一版 直行叠加
                //bool ifMoreThan20 = false;
                ////  string[] lockedLength = instr.locked_cell.Split(';');
                ////去除空;
                //string[] lockedLength = instr.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries);
                ////世仓 单词只能发送 20 个货格  当前地图最长是31  所以只限制1次
                ////这最长20个格子是 变更 直行 + 直行 后才能进
                //if (lockedLength.Length > 20 && string.Equals(instr.Cache_locked_cell,"-") && string.Equals(instr.Cache_end_cell,"-") && instr.MoreThan20 == 0)//string.IsNullOrEmpty(instr.Cache_locked_cell) && string.IsNullOrEmpty(instr.Cache_end_cell)
                //{
                //    //锁的货格子多于20个
                //    //截取前 15  个 修改终点  终点是  lockCell  截取的前15个点 最后一个点  更新新的LckCell  和 终点

                //    //截取前15个 0-14
                //    var subset = lockedLength.Take(15).ToArray();

                //    //多锁定一个货位 锁定到前16个
                //    string subsetString = string.Join(";", lockedLength.Take(16));

                //    //截取的终点 第15个点
                //    string endPoint = subset.Length >= 15 ? subset[14].Split(';').LastOrDefault() : string.Empty;

                //    //15个之后的元素 第16个及以后
                //    string[] remainingItems = lockedLength.Skip(14).ToArray();
                //    string remainingString = string.Join(";", remainingItems);


                //    //修改 当前任务的end_cell 和 locked_cell 和 Cache_end_cell  和 Cache_locked_cell

                //    //这种多锁定的任务 Cache_locked_cell 的是多锁定之前的
                //    //当前小任务  15个之后的元素  16个之前的锁定货位  15个点
                //    var re = await rmsInstructionsRepository.UpdateRmsInstrForwardAndForward(instr, remainingString, subsetString, endPoint);
                //    // var re = await rmsInstructionsRepository.UpdateRmsInstrForwardAndForward(instr, instr.locked_cell, instr.locked_cell, endPoint);
                //    if (re)
                //    {
                //        //修改20个格超距离的
                //        ifMoreThan20 = true;
                //        string newRemark1 = instr.rms_no + "当前任务超20格,已经自动变更";
                //        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark1);
                //        _logger.LogInformation(1, "修改当前行KingKUnssss");
                //    }
                //    return;

                //}

                //if (lockedLength.Length > 20 && !string.Equals(instr.Cache_locked_cell, "-") && !string.Equals(instr.Cache_end_cell, "-") && instr.MoreThan20 != 0)//string.IsNullOrEmpty(instr.Cache_locked_cell) && string.IsNullOrEmpty(instr.Cache_end_cell)
                //{
                //    //锁的货格子多于20个
                //    //截取前 15  个 修改终点  终点是  lockCell  截取的前15个点 最后一个点  更新新的LckCell  和 终点

                //    //截取前15个 0-14
                //    var subset = lockedLength.Take(15).ToArray();

                //    //多锁定一个货位 锁定到前16个
                //    string subsetString = string.Join(";", lockedLength.Take(16));

                //    //截取的终点 第15个点
                //    string endPoint = subset.Length >= 15 ? subset[14].Split(';').LastOrDefault() : string.Empty;

                //    //15个之后的元素 第16个及以后
                //    string[] remainingItems = lockedLength.Skip(14).ToArray();
                //    string remainingString = string.Join(";", remainingItems);


                //    //修改 当前任务的end_cell 和 locked_cell 和 Cache_end_cell  和 Cache_locked_cell

                //    //这种多锁定的任务 Cache_locked_cell 的是多锁定之前的
                //    //当前小任务  15个之后的元素  16个之前的锁定货位  15个点
                //    var re = await rmsInstructionsRepository.UpdateRmsInstrForwardAndForward(instr, remainingString, subsetString, endPoint);
                //    // var re = await rmsInstructionsRepository.UpdateRmsInstrForwardAndForward(instr, instr.locked_cell, instr.locked_cell, endPoint);
                //    if (re)
                //    {
                //        //修改20个格超距离的
                //        ifMoreThan20 = true;
                //        string newRemark1 = instr.rms_no + "当前任务超20格,已经自动变更";
                //        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark1);
                //        _logger.LogInformation(1, "修改当前行KingKUnssss");
                //    }
                //    return;

                //}
                #endregion

                bool ifMoreThan20 = false;
                string[] lockedLength = instr.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries);

                string[] cellsKUn = instr.locked_cell.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                int endIndexExceptKUn = Array.IndexOf(cellsKUn, instr.end_cell);

                string[] tempResultKUn = endIndexExceptKUn >= 0
                    ? cellsKUn.Take(endIndexExceptKUn + 1).ToArray()    // 截取到 endIndex 之前
                    : cellsKUn;
                int startIndexKUn = Array.IndexOf(tempResultKUn, instr.start_cell);
                string[] resultKun = startIndexKUn >= 0
                    ? tempResultKUn.Skip(startIndexKUn).ToArray()      // 从 start_cell 开始（包括自身）
                    : tempResultKUn;




                //if (lockedLength.Length > 20 && string.Equals(instr.Cache_locked_cell, "-") && string.Equals(instr.Cache_end_cell, "-") && instr.MoreThan20 == 0)//string.IsNullOrEmpty(instr.Cache_locked_cell) && string.IsNullOrEmpty(instr.Cache_end_cell)
                if (resultKun.Length > 20 && lockedLength.Length > 20 && string.Equals(instr.Cache_locked_cell, "-") && string.Equals(instr.Cache_end_cell, "-") && instr.MoreThan20 == 0)
                {
                    var subset = lockedLength.Take(15).ToArray();
                    string subsetString = string.Join(";", lockedLength.Take(15));
                    string endPoint = subset.Length >= 15 ? subset[14].Split(';').LastOrDefault() : string.Empty;
                    string[] remainingItems = lockedLength.Skip(14).ToArray();
                    string remainingString = string.Join(";", remainingItems);
                    var re = await rmsInstructionsRepository.UpdateRmsInstrForwardAndForward(instr, remainingString, subsetString, endPoint);
                    if (re)
                    {
                        ifMoreThan20 = true;
                        string newRemark1 = instr.rms_no + "当前任务超20格,已经自动变更";
                        await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark1);
                        _logger.LogInformation(1, "修改当前行KingKUnssss");
                    }
                    return;

                }

                //Cache_end_cell
                if (!string.Equals(instr.Cache_locked_cell, "-") && string.Equals(instr.Cache_end_cell, "-") && instr.MoreThan20 >= 1 && instr.MoreThan20Rec > 0 && instr.MoreThan20Rec == instr.MoreThan20)
                {

                    int pos = instr.Cache_locked_cell.IndexOf(instr.lastEndCell);
                    if (pos >= 0 && pos < instr.Cache_locked_cell.Length)
                    {
                        lockedLength = instr.Cache_locked_cell.Substring(pos).Split(';', StringSplitOptions.RemoveEmptyEntries);
                    }
                    if (lockedLength.Length > 20)
                    {
                        var subset = lockedLength.Take(15).ToArray();
                        string subsetString = string.Join(";", lockedLength.Take(16));
                        string endPoint = subset.Length >= 15 ? subset[14].Split(';').LastOrDefault() : string.Empty;
                        string[] remainingItems = lockedLength.Skip(14).ToArray();
                        string remainingString = string.Join(";", remainingItems);
                        var re = await rmsInstructionsRepository.UpdateRmsInstrForwardAndForwardMore(instr, remainingString, subsetString, endPoint);
                        if (re)
                        {
                            ifMoreThan20 = true;
                            string newRemark1 = instr.rms_no + "当前任务超20多次,已经自动变更多次";
                            await rmsInstructionsRepository.UpdateRmsInstrRemak(instr, newRemark1);
                            _logger.LogInformation(1, "修改当前行KingKUnssss222");
                        }
                        return;

                    }
                }






                #endregion

                #region  4.发送报文
                // ========== KingKUn 1.0 Step6：Dispatch 组包下发 ==========
                LogSendPipelinePhase(instr, SendPipelinePhase.Dispatch, "build and send telegram");
                #region  获取下一条任务
                var TempNext = await com.GetNextInstr(instr, serviceProvider);
                var next = TempNext;
                #endregion

                #region 业务场景只写判断当前能提供的信息  协议解析部分留在驱动里面写

                /*1.起点货位
                 * 2.终点货位
                 * 3.起点对应的rms货位
                 * 4.起点对应的设备号
                 * 5.终点对应的rms货位
                 * 6.终点对应的设备号
                 * 7.WMS下发的大任务号
                 * 8.WCS下发的小任务号
                 * 9.托盘号
                 * 10.发送的命令字  （命令字 如果 是1 判断方向 用电气时时上报的朝向判断   其他用命令字判断  发送时候校验下？）
                 * 11. 经过的货格数  lock取    高度
                 * 12.行走的方向
                 * 13.行走的偏移量
                 * 14.判断是在子轨还是母轨行走
                 * 
                 * **/


                #region  固定变量赋值
                // 当前车
                int intRmsNo = instr.rms_no;
                //1.起点货位
                string strStartCellSend = instr.start_cell;
                //2.终点货位
                string strEndCellSend = instr.end_cell;

                //3.起点对应的rms货位 01-27-06  z- x -y
                string intStartCell_code_rmsSend = startCell.cell_code_rms;
                //4.起点对应的设备号
                //   int strStartindexSend = Convert.ToInt32(startCell.cell_code_wms);
                int strStartindexSend = string.IsNullOrEmpty(startCell?.cell_code_wms) ? 0 : Convert.ToInt32(startCell.cell_code_wms);
                //5.终点对应的rms货位
                string intEndCell_Code_rmsSend = endCell.cell_code_rms;
                //6.终点对应的设备号
                // string strEndindexSend = endCell.cell_code_wms;
                int strEndindexSend = string.IsNullOrEmpty(endCell?.cell_code_wms) ? 0 : Convert.ToInt32(endCell.cell_code_wms);
                //7.WMS下发的大任务号
                long longTaskNo = instr.task_no;
                // 8.WCS下发的小任务号
                int intInstructionNo = instr.instructions_no;
                string strPalletBarcode = string.Empty;
                #endregion

                #region  命令字判断
                //10.发送的命令字  （命令字 如果 是1 判断方向 用电气时时上报的朝向判断   其他用命令字判断  发送时候校验下？）
                //1.判断命令字 默认拆分任务命令字都是1 先判断当前车自己的朝向  用自己的朝向 TowardX   X运动方向 
                //2.判断第一段任务 起点终点的X和Y    X相等就是沿着Y方向运动   Y相等就是沿着X方向运动
                //3.判断下一段任务 有下一段任务 判断下一段任务跟这一段任务的方向  确定方向修改命令字 
                //4.标记出拐点  不用标记是哪个方向 用向量共线法   方向用起点和终点X和Y就能确定
                //5.取出 1.命令字 2.当前任务的朝向  3.需要换向  4.命令字变了更新命令字 5.取出当前段任务是不是边缘（预留 后续有的车到边缘需要知道的）
                //3.当前任务 第一任务需要换向不 
                var ifNeedReversing = false;
                // 12 2.当前任务朝向取值 行走的朝向  -1是未分派方向  
                // Up = 1,
                //Down = 2,
                //Left = 3,
                //Right = 4
                int intCurDirectionValue = -1;
                //5.是不是边缘
                int intifEdge = 0;
                //当前任务起点货位对应货位表中行
                var lineNode1 = com.GetCellFromZXY(instr.start_cell);
                //当前任务终点货位对应货位表中行
                var lineNode2 = com.GetCellFromZXY(instr.end_cell);
                //当前车的内存值
                // KingKUn 1.0 Step8.1：朝向优先热态（旧：仅 CGetInfo）
                MDevice CurDeviceInfo = cGetInfo.GetDeviceInfo(intRmsNo);
                int towardX = CurDeviceInfo?.TowardX ?? 0;
                if (UseVehicleRuntimeStore && vehicleRuntimeStore.TryGetFresh(intRmsNo, out var towardSnap))
                {
                    towardX = towardSnap.TowardX;
                }
                // 命令字1 是直行
                if (instr.device_command_index == 1)
                {
                    //取出当前车的内存值
                    //5.当前任务终点是不是边缘
                    var ifEdge = lineNode2.is_edge;
                    intifEdge = ifEdge;
                    #region  1.第一段任务 当前任务
                    //判断 当前任务朝向   2.当前任务朝向取值
                    var directionValue = pLogicAlgorithm.GetDirection(lineNode1.f_x, lineNode1.f_y, lineNode2.f_x, lineNode2.f_y);
                    intCurDirectionValue = Convert.ToInt32(directionValue);

                    //当前车朝向定义  siasun定义的   0是子轨  1是母轨
                    // string CurVehicle = CurDeviceInfo.TowardX switch
                    string CurVehicle = towardX switch
                    {
                        0 => "Y",
                        1 => "X",
                        _ => "CNM"
                    };
                    //当前任务朝向定义
                    string CurTask = Convert.ToInt32(directionValue) switch
                    {
                        1 or 2 => "Y",
                        3 or 4 => "X",
                        _ => "TNM"
                    };

                    //同向 就是不需要换向  命令字不变
                    if (CurVehicle != CurTask)
                    {
                        if (string.Equals(instr.Cache_end_cell, "-") && instr.MoreThan20 != 0)
                        {
                            //直行加直行的 第二段不变

                        }
                        else
                        {
                            //1.命令字 
                            instr.device_command_index = 2;
                            //3.需要换向
                            ifNeedReversing = true;
                            var re = await rmsInstructionsRepository.UpdateRmsInstrDeviceCommand(instr.instructions_no, 2);
                            if (!re)
                            {
                                //  _logger.LogInformation("DealInstrWithStatus**换向任务修改命令字失败**修改命令字为："+ instr.device_command_index.ToString()+"**小任务号:"+instr.instructions_no+"**大任务号:"+instr.task_no);
                                _logger.LogInformation(1, $"DealInstrWithStatus**换向任务修改命令字失败**修改命令字为：{instr.device_command_index}**小任务号:{instr.instructions_no}**大任务号:{instr.task_no}");
                                return;
                            }
                            _logger.LogInformation(1, $"DealInstrWithStatus**换向任务修改命令字**修改命令字为1：{instr.device_command_index}**小任务号:{instr.instructions_no}**大任务号:{instr.task_no}");
                        }

                    }
                    #endregion

                    #region  2.第二段任务  Next  修改下一段任务命令字  取出拐点 
                    //增加个拐点概念    第一段任务完成时候 下一段任务是不是需要拐点
                    //第二段任务需要 先换向在运行  那么上一段任务的终点就是拐点
                    //取出拐点坐标
                    string strTurnPoint = "";
                    //endtype 是转向点 = 2
                    int intEndtype = 0;
                    if (next != null && next.start_cell == instr.end_cell)
                    {
                        //没用应为起点是上一段任务的终点
                        var lineNodeNextStr = com.GetCellFromZXY(next.start_cell);
                        var lineNodeNextEnd = com.GetCellFromZXY(next.end_cell);
                        Node p1 = new Node(Convert.ToInt32(lineNode1.f_x), Convert.ToInt32(lineNode1.f_y));
                        Node p2 = new Node(Convert.ToInt32(lineNode2.f_x), Convert.ToInt32(lineNode2.f_y));
                        Node p4 = new Node(Convert.ToInt32(lineNodeNextEnd.f_x), Convert.ToInt32(lineNodeNextEnd.f_y));

                        //计算两个向量的叉积，如果叉积为0，则共线
                        var crossProduct = (p2.X - p1.X) * (p4.Y - p1.Y) - (p2.Y - p1.Y) * (p4.X - p1.X);
                        if (crossProduct != 0)
                        {
                            //不共线，则说明是拐点
                            intEndtype = 2;
                            //第二段任务需要修改命令字
                            if (next is { device_command_index: not 2 })
                            {
                                //下一段任务需要 先换向在直行
                                next.device_command_index = 2;
                                //拐点坐标  (以后拓展 如果直行不能走  可以先换向等着)
                                strTurnPoint = next.start_cell;
                                //修改命令字
                                var re = await rmsInstructionsRepository.UpdateRmsInstrDeviceCommand(next.instructions_no, 2);
                                if (!re)
                                {
                                    _logger.LogInformation(1, $"DealInstrWithStatus**换向任务修改命令字失败**修改命令字为：{next.device_command_index}**小任务号:{next.instructions_no}**大任务号:{next.task_no}");
                                    return;
                                }
                                _logger.LogInformation(1, $"DealInstrWithStatus**换向任务修改命令字成功**修改命令字为2：{next.device_command_index}**小任务号:{next.instructions_no}**大任务号:{next.task_no}***instr.start_cell:{instr.start_cell}****");
                            }
                        }
                        //else
                        //{
                        //    //1.如果下一段任务还是执行   给当前任务加标识，给下一条小任务加标识 标识是当前任务号  增加个内存标识
                        //    //2.当前任务发送成功的时候  给自己状态更新为-1   下一条小任务发送时候有执行+直行标识  不判断车运动和静止

                        //    //1.修改直行+ 直行的时候  需要判断当前任务是不是直行 + 直行的标识的不是的才可以发直行+ 直行 并且判断当前直行加直行缓存那个有没有  也有的话也不能发
                        //    //if (!string.Equals(instr.end_cell, instr.Cache_end_cell))
                        //    //{
                        //    //    //发过直行加直行的就不能在发了
                        //    //    if (instr.ForwardRunAndRun == 0)
                        //    //    {
                        //    //        await rmsInstructionsRepository.updateForwardRunAndRun(next.instructions_no, instr.instructions_no);
                        //    //        ForwardAndForward=true;
                        //    //    }
                        //    //}
                        //}
                    }
                    #endregion

                }
                //命令字2是 先换向在直行
                else if (instr.device_command_index == 2)
                {

                    #region  1.当前任务的具体朝向留作备用
                    //判断 当前任务朝向   2.当前任务朝向取值
                    var directionValue = pLogicAlgorithm.GetDirection(lineNode1.f_x, lineNode1.f_y, lineNode2.f_x, lineNode2.f_y);
                    intCurDirectionValue = Convert.ToInt32(directionValue);
                    #endregion


                    //5.当前任务终点是不是边缘
                    var ifEdge = lineNode2.is_edge;
                    intifEdge = ifEdge;
                    ifNeedReversing = true;


                    #region  2.第二段任务  Next  修改下一段任务命令字  取出拐点 
                    //增加个拐点概念    第一段任务完成时候 下一段任务是不是需要拐点
                    //第二段任务需要 先换向在运行  那么上一段任务的终点就是拐点
                    //取出拐点坐标
                    string strTurnPoint = "";
                    //endtype 是转向点 = 2
                    int intEndtype = 0;
                    if (next != null && next.start_cell == instr.end_cell)
                    {
                        //没用应为起点是上一段任务的终点
                        var lineNodeNextStr = com.GetCellFromZXY(next.start_cell);
                        var lineNodeNextEnd = com.GetCellFromZXY(next.end_cell);
                        Node p1 = new Node(Convert.ToInt32(lineNode1.f_x), Convert.ToInt32(lineNode1.f_y));
                        Node p2 = new Node(Convert.ToInt32(lineNode2.f_x), Convert.ToInt32(lineNode2.f_y));
                        Node p4 = new Node(Convert.ToInt32(lineNodeNextEnd.f_x), Convert.ToInt32(lineNodeNextEnd.f_y));

                        //计算两个向量的叉积，如果叉积为0，则共线
                        var crossProduct = (p2.X - p1.X) * (p4.Y - p1.Y) - (p2.Y - p1.Y) * (p4.X - p1.X);
                        if (crossProduct != 0)
                        {
                            //不共线，则说明是拐点
                            intEndtype = 2;
                            //第二段任务需要修改命令字
                            if (next is { device_command_index: not 2 })
                            {
                                //下一段任务需要 先换向在直行
                                next.device_command_index = 2;
                                //拐点坐标  (以后拓展 如果直行不能走  可以先换向等着)
                                strTurnPoint = next.start_cell;
                                //修改命令字
                                var re = await rmsInstructionsRepository.UpdateRmsInstrDeviceCommand(next.instructions_no, 2);
                                if (!re)
                                {
                                    _logger.LogInformation(1, $"DealInstrWithStatus**换向任务修改命令字失败**修改命令字为：{next.device_command_index}**小任务号:{next.instructions_no}**大任务号:{next.task_no}");
                                    return;
                                }
                                _logger.LogInformation(1, $"DealInstrWithStatus**换向任务修改命令字成功**修改命令字为3：{next.device_command_index}**小任务号:{next.instructions_no}**大任务号:{next.task_no}****start_cell:{next.start_cell}****next.end_cell:{next.end_cell}****instr.end_cell:{instr.end_cell}****Send:{instr.instructions_no_send}");
                            }
                        }
                    }
                    #endregion


                    #region 特殊逻辑   直行+直行的 第二段命令字都要修改为1

                    #endregion
                }


                int intDevice_command_index = instr.device_command_index;
                //更新数据库
                #endregion

                //11. 经过的货格数  lock取  每一段任务判断行走经过的货格数

                #region  正常的 没有多加的 
                int step = (startCell.f_y == endCell.f_y, startCell.f_x == endCell.f_x) switch
                {
                    (true, false) => Convert.ToInt32(Math.Abs(endCell.f_x - startCell.f_x)),
                    (false, true) => Convert.ToInt32(Math.Abs(endCell.f_y - startCell.f_y)),
                    _ => 0
                };
                #endregion

                #region 注释 没用的
                //int stepp2 = 0;
                //string[] lockedZXY = instr.locked_cell.Split(';');
                //foreach (var zxy in lockedZXY)
                //{
                //    if (zxy.Length == 0)
                //    {
                //        continue;
                //    }
                //    if (zxy == startCell.cell_code)
                //    {
                //        continue;
                //    }
                //    var lcell = com.allCell.Where(a => a.cell_code == zxy ).FirstOrDefault();//&& a.cell_code_rms > 0
                //    if (lcell != null)
                //    {
                //        stepp2++;
                //    }
                //    if (instr.end_cell == zxy)
                //    {
                //        //多锁定了一个货位，所以到达终点货位，后面的不增加步长
                //        break;
                //    }
                //}
                //if (stepp2 < step)
                //{
                //    step = stepp2;
                //}
                #endregion

                #region 特殊 小车走过多锁点的  当前lock是多算的 需要剔除
                //O (n²) 降为 O (n)

                var cellLookup = com.allCell.ToDictionary(a => a.cell_code);

                //var step2 = instr.locked_cell
                //    .Split(';', StringSplitOptions.RemoveEmptyEntries)
                //    .TakeWhile(zxy => zxy != instr.end_cell)
                //    .Where(zxy => zxy != startCell.cell_code)
                //    .Count(zxy => cellLookup.TryGetValue(zxy, out _));

                //step = Math.Min(step, step2);


                // 获取完整路径（包括终点）
                var fullPath = instr.locked_cell
                    .Split(';', StringSplitOptions.RemoveEmptyEntries)
                    .ToList();

                // 找到终点在路径中的位置
                var endIndex = fullPath.IndexOf(instr.end_cell);
                var pathToEnd = endIndex >= 0
                    ? fullPath.Take(endIndex + 1).ToList()  // 包含终点的路径
                    : fullPath;  // 如果找不到终点，使用完整路径

                // 计算有效货格数（排除起点，且确保在cellLookup中存在）
                var step2 = pathToEnd
                    .Where(zxy => zxy != startCell.cell_code)
                    .Count(zxy => cellLookup.TryGetValue(zxy, out _));

                step = Math.Min(step, step2);

                #endregion

                //11.取出算的步长 经过的货格数
                int intPoint_Count = step;

                //车的高度  有四种  0 是不正常状态   1 低位  - 子轨内运行   2-中位 子轨内载货运行  3 - 高位 主轨 运行  载货在通道 或者 子轨都得是中位
                //根据任务类型和轨道类型 和当前车有货 无货状态 判定高度
                //逻辑  1.任务类型  2.判断轨道    直接就嫩逻辑判断出车因该是什么高度  原来是什么高度
                //可以判断当前应该是高位底位  但是子轨到母轨这种  是不是不同家车 不一样
                //高度代码预留了  
                //做高度检测判断  
                //13.行走的偏移量

                #region  13.行走的偏移量  写的不对  应该配置当前的的   间距表在表中填的时候需要作和 填的 和
                int intxSeerStar = 0;
                int intySeerStar = 0;
                int intxSeerEnd = 0;
                int intySeerEnd = 0;
                //起点偏移量
                if (lineNode1.x_seer != null)
                {
                    intxSeerStar = lineNode1.x_seer;
                }
                if (lineNode1.y_seer != null)
                {
                    intySeerStar = lineNode1.y_seer;
                }
                if (lineNode2.x_seer != null)
                {
                    intxSeerEnd = lineNode2.x_seer;
                }
                if (lineNode2.y_seer != null)
                {
                    intySeerEnd = lineNode2.y_seer;
                }


                //终点偏移量

                //判断方向  利用方向 取出每一段的货格间距
                //int intxSeer = (int?)(lineNode2.x_seer ?? 0);
                //int intySeer = (ushort)(lineNode2.y_seer ?? 0);
                //排或者列方向的坐标偏移量数组
                List<int> differences = new List<int>();
                List<int> tempSeerValues = new List<int>();
                string[] cells = instr.locked_cell.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                _logger.LogInformation(1, "当前算距离的锁为：" + instr.locked_cell.ToString());
                int endIndexExcept = Array.IndexOf(cells, instr.end_cell);

                string[] tempResult = endIndexExcept >= 0
                    ? cells.Take(endIndexExcept + 1).ToArray()    // 截取到 endIndex 之前
                    : cells;
                int startIndex = Array.IndexOf(tempResult, instr.start_cell);
                string[] result = startIndex >= 0
                    ? tempResult.Skip(startIndex).ToArray()      // 从 start_cell 开始（包括自身）
                    : tempResult;
                // 未找到则返回全部
                foreach (string cell in result)
                {
                    if (cell =="-")
                    {
                        continue;
                    }
                    var currentCell = com.GetCellFromZXY(cell);
                    if (instr.start_cell != instr.end_cell)
                    {
                        if (intCurDirectionValue > 2)
                        {
                            tempSeerValues.Add(currentCell.x_seer);
                        }
                        else
                        {
                            tempSeerValues.Add(currentCell.y_seer);
                        }

                    }
                }
                if (tempSeerValues.Count >= 2)
                {
                    for (int i = 1; i < tempSeerValues.Count; i++)
                    {
                        // 下一个货位的x_seer减上一个货位的x_seer
                        //    int difference = tempSeerValues[i] - tempSeerValues[i - 1];
                        int difference = Math.Abs(tempSeerValues[i] - tempSeerValues[i - 1]);
                        differences.Add(difference);
                    }
                }

                //Update KUn 3.0 防止乱截  直行+直行
                bool isValid = (differences?.Count ?? 0) > 20;
                if (isValid)
                {
                    var UpdateRemark = "当前锁定货位长度异常!";
                    if (!string.Equals(UpdateRemark, instr.remark))
                    {
                        instr.remark = UpdateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;
                }



                #endregion

                #region  托盘号发值还是空   世仓要求 有货就要发托盘条码  放货不能发   取货能发
                if (rmsTasks.status == 2)
                {
                    // 9.托盘号
                    //strPalletBarcode = instr.pallet_barcode;
                    //strPalletBarcode = instr.pallet_barcode?[..20] ?? instr.pallet_barcode;
                    strPalletBarcode = instr.pallet_barcode?.Length > 20 ? instr.pallet_barcode[..20] : instr.pallet_barcode ?? "";
                }
                if (CurDeviceInfo.SplitByte_0 == 1 && rmsTasks.status != 4)
                {
                    // 9.托盘号
                    //strPalletBarcode = instr.pallet_barcode;
                    //strPalletBarcode = instr.pallet_barcode?[..20] ?? instr.pallet_barcode;
                    strPalletBarcode = instr.pallet_barcode?.Length > 20 ? instr.pallet_barcode[..20] : instr.pallet_barcode ?? "";
                }
                _logger.LogInformation(1, "DealInstrWithStatus_Send****条码****" + strPalletBarcode + "***调度任务号****" + instr.instructions_no + "***发送任务号***" + instr.instructions_no_send);
                #endregion

                #region  校验用的逻辑有货/无货 1-有货，2-无货 
                //利用逻辑判断是否 逻辑有货  判断当前车是哪一步
                ushort luoji = await pLogicAlgorithm.GetRmsLogicHaveGoods(rmsTasks);
                //只判断小车行走任务  不判断 取货 和放货动作任务
                if (luoji == 0 && instr.start_cell != instr.end_cell)
                {
                    //其他的待添加
                    string UpdateRemark = "计算逻辑有货时，出错，请检查";
                    if (!string.Equals(UpdateRemark, instr.remark))
                    {
                        instr.remark = UpdateRemark;
                        instr.instructions_level = 996;
                        await rmsInstructionsRepository.UpdateRmsInstrRemakAndTaskLevel(instr);
                        string ControllerName = instr.pallet_barcode;
                        int logicValue = instr.instructions_no;
                        _logger.LogError("DealInstrWithStatus: 发送任务时候逻辑有货异常。计算逻辑有货时出错，请检查程序。条码{ControllerName}***逻辑有货任务号={LogicValue}", ControllerName, logicValue);
                    }

                    return;
                }
                #endregion

                #region 14.判断是在子轨还是母轨上   （按照起点和终点查的）
                //14.判断在子轨 还是在母轨上行走

                //送货途中，且在子轨道，则高度为3
                //根据当前  在哪个轴  和 当前任务状态 判断出当前车高度   代码没开发  这块可以做个校验
                //起点和终点是母轨1   子轨2   判断起始点和终点分别在哪
                int startIsMu = 0;
                int endIsMu = 0;
                if (startCell.cell_type == 10 && (startCell.double_fork == 0 || startCell.double_fork == null))
                {
                    startIsMu = 1;
                }
                else
                {
                    startIsMu = 2;
                }
                if (endCell.cell_type == 10 && (endCell.double_fork == 0 || endCell.double_fork == null))
                {
                    endIsMu = 1;
                }
                else
                {
                    endIsMu = 2;
                }
                #endregion

                #endregion

                #region 15.判断需要不需要开门  给世仓下发任务写值
                //关门-2  开门-3 
                int DoorOpen = 1;
                //if (instr.ifPassDoor == "on" && instr.DoorClosingSign.Length<4)
                //{
                //    DoorOpen = 2;
                //}
                if (instr.ifPassDoor == "on")
                {
                    DoorOpen = 3;
                }
                #endregion




                #region  SiaSUN 没转换的报文信息
                //发送的结构体  siasun 没转换的222
                SendRCSTaskMessage sendRCSTaskMessage = new SendRCSTaskMessage()
                {
                    startFlag = 1,        //开始标志
                    taskNo = Convert.ToInt32(longTaskNo),      //大任务号
                    CommandType = intDevice_command_index,  //命令类型
                    TaskID = intInstructionNo,         //命令序列号  小任务号 
                    TaskIDSend = instr.instructions_no_send,         //命令序列号  发给世仓的  每次发新的
                    FromDevice = strStartindexSend,     //起点设备
                    FromBay = Convert.ToInt32(strStartCellSend.Substring(3, 2)),        //起点列号X  z-x-y z- x -y 01-27-06
                    FromRow = Convert.ToInt32(strStartCellSend.Substring(6)),        //起点排号Y
                    FromTier = Convert.ToInt32(strStartCellSend.Substring(0, 2)),       //起点层号
                    ToDevice = strEndindexSend,     //终点设备
                    ToBay = Convert.ToInt32(strEndCellSend.Substring(3, 2)),        //终点列号
                    ToRow = Convert.ToInt32(strEndCellSend.Substring(6)),      //终点排号
                    ToTier = Convert.ToInt32(strEndCellSend.Substring(0, 2)),       //终点层号
                    PalletID = strPalletBarcode,       //托盘号
                    Point_Count = intPoint_Count,        //经过的货格数
                    Offset = differences.ToArray(),      //排或者列方向的坐标偏移量数组
                    MaxSpeed = 0,        //最大车速
                    MaxAcc = 0,        //最大加速度
                    MaxDcc = 0,        //最大减速度
                    CTN_Weight = 0,        //最大减速度  int
                    intRmsNo = intRmsNo,        //当前车号 int
                    strStartCellSend = strStartCellSend,       //起点货位 int
                    strEndCellSend = strEndCellSend,        //终点货位 int
                    intStartCell_code_rmsSend = intStartCell_code_rmsSend,        //起点对应的rms货位
                    strStartindexSend = strStartindexSend,        //起点对应的设备号
                    intEndCell_Code_rmsSend = intEndCell_Code_rmsSend,       //终点对应的rms货位
                    strEndindexSend = intEndCell_Code_rmsSend,       //终点对应的rms货位
                    ifNeedReversing = ifNeedReversing,        //第一条是不是需要换向
                    intCurDirectionValue = intCurDirectionValue,        //当前任务朝向取值   // Up = 1, //Down = 2,    //Left = 3,  //Right = 4
                    intifEdge = intifEdge,        //1是边缘 0不是边缘
                    intDevice_command_index = intDevice_command_index,        //设备命令
                    startIsMu = startIsMu,        //起点母轨   子轨 1 母轨是2
                    endIsMu = endIsMu,        //终点是母轨   子轨 1 母轨是2
                    intxSeerStar = intxSeerStar, //X的偏移量 求和的 起点
                    intySeerStar = intySeerStar,  //Y的偏移量 求和的 起点
                    intxSeerEnd = intxSeerEnd,    //X的偏移量 求和的  终点
                    intySeerEnd = intySeerEnd,      //Y的偏移量 求和的 终点
                    intDoorOpen = DoorOpen
                };

                #endregion
                #endregion

                #region     5. 锁集合  层  发送标识
                //检查要发送的指令，经过的坐标是否被其他车锁定
                //当前锁定的货位
                string willLockCell = instr.locked_cell;

                //当前任务的层
                int intZ = Convert.ToInt32(endCell.f_z);

                //是否可以发送的标识
                var lockedCellOK = true;
                #endregion

                //设备指令  判断移动指令的  非移动指令的不做判断 
                if (instr.device_command_index < 3)
                {
                    #region 判断下一段任务需要不需要被锁
                    //正常任务 没有截断的
                    if (next != null && next.start_cell == instr.end_cell)
                    {
                        //intZ = Convert.ToInt32(next.end_cell.Substring(0, 2));
                        ////只设置了连续出库口 抢占点位
                        //var endCellWMS = com.GetCellFromZXY(rmsTasks.End_Cell);
                        //string strRucan = string.Empty;
                        //string strIntersection = "None";
                        //if (endCellWMS.cell_code_wms != null)
                        //{
                        //    strRucan = endCellWMS.cell_code_wms.ToString() + "截取点";
                        //}
                        //if (strRucan!=null)
                        //{
                        //    strIntersection = com.GetDictValue(strRucan);
                        //}
                        //string strIntersection = com.GetCellFromZXY(rmsTasks.End_Cell)?.cell_code_wms switch
                        //{
                        //    { Length: > 0 } cellCode => com.GetDictValue($"{cellCode}截取点"),
                        //    _ => "None"
                        //};

                        int Z = Convert.ToInt32(next.end_cell[..2]);
                        string strIntersection = com.GetCellFromZXY(rmsTasks.End_Cell)?.cell_code_wms;
                        if (strIntersection.StartsWith("4"))
                        {
                            strIntersection = "None";
                        }
                        else
                        {

                            strIntersection = strIntersection switch
                            {
                                { Length: > 0 } cellCode => com.GetDictValue($"{cellCode}截取点"),
                                _ => "None"
                            };
                        }



                        strIntersection = $"{intZ:D2}-{strIntersection}";

                        if (strIntersection.Length != 8)
                        {
                            strIntersection = "???????";
                        }


                        //string strIntersection = $"{intZ:D2}-21-19";


                        //Update KUn 2.0 增加多锁定下一段路径得补充逻辑  参数  rmsTasks string nextLockedCell
                        //1.锁定下一段时候 做判断 1.1先判断当前任务步骤是 是1 还是3
                        //2.是1 判断起点 是不是货位 ，是2 判断终点是不是货位
                        //利用货位找出当前通道有车不
                        //有车 判断 取出锁定的下一段 终点位置
                        //对应的X 是不是跟终点（逻辑2的）的X相等，
                        //相等判断Y  终点Y大于任务Y，Y+1 新坐标，反之Y-1新坐标
                        //利用新坐标判断当前通道有无车，有车多锁定的下一段 去掉终点
                        var arr = next.locked_cell.Split(';', StringSplitOptions.RemoveEmptyEntries);
                        //string res = arr.Length > 1 ? string.Join(";", arr.Take(arr.Length - 1)) : next.locked_cell;
                        string res = arr.Length > 1 ? string.Join(";", arr.Take(arr.Length)) : next.locked_cell;

                        var zhijiaoPoint = com.GetDictValue("直角节点");

                        #region 1.起点是货位，将下一段路径也提前锁住 Update KUn 2.0
                        if (startCell.cell_type == 1)
                        {

                            //将下一段也锁定   出库口十字路口 抢占原则   
                            if (willLockCell.Contains(next.locked_cell) == false)
                            {
                                // string currentLocked = instr.locked_cell;
                                string nextLoced = next.locked_cell;
                                //是出库口 的任务 和换层的任务不锁终点区域   下一段  抢占原则谁到这谁占用  拿自己锁
                                if (endCell.cell_type == 10 && endCell.double_fork == 1 && endCell.cell_code_wms != null)
                                {
                                    int chukuConveyorStart1 = nextLoced.IndexOf(strIntersection);
                                    //int chukuConveyorStart1 = nextLoced;
                                    if (chukuConveyorStart1 > 0)
                                    {
                                        nextLoced = nextLoced.Substring(0, chukuConveyorStart1);
                                        //nextLoced = nextLoced;
                                        //update KUn 2.0
                                        nextLoced = await examineEndDestion(rmsTasks, nextLoced);
                                    }
                                }
                                ////起点是货位  下一段终点是直角拐点 那下一段 不能锁直角拐点 Update KUn 4.0 不行有bug  不能这么弄
                                //if (string.IsNullOrEmpty(zhijiaoPoint) == false)
                                //{
                                //    var zhijiao = zhijiaoPoint;
                                //    if (zhijiao.Contains(next.end_cell))
                                //    {
                                //        var res1 = arr.Length > 1 ? string.Join(";", arr.Take(arr.Length-1)) : next.locked_cell;
                                //         nextLoced = res1.Replace(strIntersection, ";");

                                //    }
                                //}

                                willLockCell += $";{nextLoced}";
                            }
                        }
                        #endregion

                        #region 2.终点是直角节点  下一段直角拐点不锁锁了影响局部太大 Update KUn 2.0
                        ////抢占点概念 直角拐点没法避让
                        //var zhijiaoPoint = com.GetDictValue("直角节点");
                        if (string.IsNullOrEmpty(zhijiaoPoint) == false)
                        {
                            var zhijiao = zhijiaoPoint;
                            if ( zhijiao.Contains(instr.end_cell))//startCell.f_x == endCell.f_x &&
                            {
                                //var nextstartCell = com.GetCellFromZXY(next.start_cell);
                                //var nextendCell = com.GetCellFromZXY(next.end_cell);
                                //if (nextstartCell.f_x != nextendCell.f_x)
                                if (zhijiao.Contains(next.end_cell))
                                {
                                    if (willLockCell.Contains(next.locked_cell) == false)
                                    {
                                        //  string normalLocked = instr.locked_cell;
                                        var nextLockedCell = next.locked_cell.Replace(strIntersection, ";");

                                        //update KUn 2.0
                                        nextLockedCell = await examineEndDestion(rmsTasks, nextLockedCell);
                                        //var nextLockedCell = next.locked_cell;

                                        //willLockCell += nextLockedCell;
                                        willLockCell += $";{nextLockedCell}";

                                    }
                                }
                                else
                                {  //安全门导致的变更
                                    if (willLockCell.Contains(res) == false)
                                    {
                                        //  string normalLocked = instr.locked_cell;
                                        var nextLockedCell = res.Replace(strIntersection, ";");
                                        //update KUn 2.0
                                        nextLockedCell = await examineEndDestion(rmsTasks, nextLockedCell);
                                        //var nextLockedCell = next.locked_cell;

                                        //willLockCell += nextLockedCell;
                                        willLockCell += $";{nextLockedCell}";

                                    }

                                }


                                //// 处理锁定单元格并避免重复
                                //var processedLockedCell = next.locked_cell.Replace(strIntersection, ";");
                                //if (!willLockCell.Contains(processedLockedCell))
                                //{
                                //    willLockCell += processedLockedCell;
                                //}
                            }
                        }
                        #endregion

                        #region   3.如果穿货位，也要检测下一段路径 ook Update KUn 2.0
                        //小任务的起点 X 等于 小任务的终点 X
                        if (startCell.f_x == endCell.f_x)
                        {
                            if (startCell.cell_type == 10 && endCell.cell_type == 10)
                            {
                                // var a = instr.locked_cell;
                                int endCellIndex = instr.locked_cell.IndexOf(endCell.cell_code);
                                if (endCellIndex != -1)
                                {
                                    var middleRoute = instr.locked_cell.Substring(0, endCellIndex);
                                    var middleRouteHaveCell = com.allCell.Where(a => middleRoute.Contains(a.cell_code) && a.cell_type == 1);
                                    if (middleRouteHaveCell?.Any() == true)
                                    {
                                        //var nextLockedCell = next.locked_cell.Replace(strIntersection, ";");
                                        //var nextLockedCell = next.locked_cell;
                                        var nextLockedCell = next.locked_cell.IndexOf(strIntersection) is var idx && idx != -1
                                                          ? next.locked_cell.Substring(0, idx)
                                                          : next.locked_cell;
                                        //update KUn 2.0
                                        nextLockedCell = await examineEndDestion(rmsTasks, nextLockedCell);
                                        //willLockCell += nextLockedCell;
                                        willLockCell += $";{nextLockedCell}";
                                    }
                                }
                            }
                        }
                        #endregion

                        #region  4.固定起点必须锁定下一段  出库口回车 ook 手工 固定起点 Update KUn 2.0 
                        var fixedStartPoint = com.GetDictValue("固定起点");
                        if (string.IsNullOrEmpty(fixedStartPoint) == false)
                        {
                            var fixedStart = fixedStartPoint;
                            //if (startCell.cell_type == 10 && startCell.double_fork == 1 && "01-01-05;01-01-06;01-01-18;01-01-17;01-21-20;01-23-20".Contains(startCell.cell_code) && instr.CommandType == 100)
                            if (startCell.cell_type == 10 && startCell.double_fork == 1 && fixedStart.Contains(startCell.cell_code) && instr.CommandType == 100)
                            {

                                if (willLockCell.Contains(next.locked_cell) == false)
                                {
                                    string nextLoced = next.locked_cell;
                                    //update KUn 2.0
                                    nextLoced = await examineEndDestion(rmsTasks, nextLoced);
                                    willLockCell += nextLoced;
                                }
                                //安全门变更的
                                //if (willLockCell.Contains(res) == false)
                                //{
                                //    string nextLoced = res;
                                //    //update KUn 2.0
                                //    nextLoced = await examineEndDestion(rmsTasks, nextLoced);
                                //    //willLockCell += nextLoced;
                                //    willLockCell += $";{nextLoced}";
                                //}
                            }
                            

                        }
                        var fixedStartPointZG = com.GetDictValue("主轨固定起点");
                        if (string.IsNullOrEmpty(fixedStartPointZG) == false)
                        {
                            var fixedStartZG = fixedStartPointZG;
                            //Update KUn lj3  固定主轨点
                            if (startCell.cell_type == 10 && startCell.double_fork == 0 && fixedStartZG.Contains(startCell.cell_code))
                            {
                                if (willLockCell.Contains(next.locked_cell) == false)
                                {
                                    string nextLoced = next.locked_cell;
                                    nextLoced = await examineEndDestion(rmsTasks, nextLoced);
                                    willLockCell += nextLoced;
                                }

                            }
                        }
                        //Update KUn LJ3 后工序过门输送直接对着母轨  所以要锁定下一段
                        var fixedStartPointCJX = com.GetDictValue("层间线固定起点");
                        if (string.IsNullOrEmpty(fixedStartPointZG) == false)
                        {
                            var fixedStartCJX = fixedStartPointCJX;
                            //Update KUn lj3  固定主轨点
                            if (startCell.cell_type == 10 && startCell.double_fork == 1 && fixedStartCJX.Contains(startCell.cell_code))
                            {
                                if (willLockCell.Contains(next.locked_cell) == false)
                                {
                                    string nextLoced = next.locked_cell;
                                    nextLoced = await examineEndDestion(rmsTasks, nextLoced);
                                    willLockCell += nextLoced;
                                }

                            }
                        }
                        #endregion

                        #region 5.起点是主轨，下一段终点是货位，将下一段路径也提前锁住
                        if (startCell.cell_type == 10 && startCell.double_fork == 0 && endCell.cell_type == 10 && endCell.double_fork == 0)
                        {
                            var nextEndCell = com.GetCellFromZXY(next.end_cell);

                            if (nextEndCell.cell_type == 1)
                            {
                                //将下一段也锁定   出库口十字路口 抢占原则   
                                if (willLockCell.Contains(next.locked_cell) == false)
                                {
                                    // string currentLocked = instr.locked_cell;
                                    //string nextLoced = next.locked_cell;
                                    ////是出库口 的任务 和换层的任务不锁终点区域   下一段  抢占原则谁到这谁占用  拿自己锁
                                    //if (endCell.cell_type == 10 && endCell.double_fork == 1 && endCell.cell_code_wms != null)
                                    //{
                                    //    int chukuConveyorStart1 = nextLoced.IndexOf(strIntersection);
                                    //    //int chukuConveyorStart1 = nextLoced;
                                    //    if (chukuConveyorStart1 > 0)
                                    //    {
                                    //        nextLoced = nextLoced.Substring(0, chukuConveyorStart1);
                                    //        //nextLoced = nextLoced;
                                    //    }
                                    //}
                                    //安全门变更
                                    string nextLoced = res;
                                    //是出库口 的任务 和换层的任务不锁终点区域   下一段  抢占原则谁到这谁占用  拿自己锁
                                    if (endCell.cell_type == 10 && endCell.double_fork == 1 && endCell.cell_code_wms != null)
                                    {
                                        int chukuConveyorStart1 = nextLoced.IndexOf(strIntersection);
                                        //int chukuConveyorStart1 = nextLoced;
                                        if (chukuConveyorStart1 > 0)
                                        {
                                            nextLoced = nextLoced.Substring(0, chukuConveyorStart1);
                                            //nextLoced = nextLoced;
                                        }
                                    }
                                    //willLockCell += nextLoced;
                                    willLockCell += $";{nextLoced}";
                                }
                            }

                            //if (nextEndCell.cell_type == 10 && nextEndCell.double_fork == 1 && nextEndCell.cell_code_wms != null)
                            //{
                            //    string nextLoced = res;
                            //    if (willLockCell.Contains(nextLoced) == false)
                            //    {
                            //        int chukuConveyorStart1 = nextLoced.IndexOf(strIntersection);
                            //        if (chukuConveyorStart1 > 0)
                            //        {
                            //            nextLoced = nextLoced.Substring(0, chukuConveyorStart1);
                            //        }
                            //        willLockCell += nextLoced;

                            //    }

                            //}

                        }
                        #endregion

                        #region 6.安全门特殊锁区间
                        if (instr.ifPassDoor == "on")
                        {
                            //var arr1 = instr.DoorClosingSign.Split(";");
                            var arr1 = instr.DoorClosingSign.Split(';', StringSplitOptions.RemoveEmptyEntries);
                            //string res1 = arr1.Length > 1 ? string.Join(";", arr1.Take(arr.Length - 1)) : instr.DoorClosingSign;
                            string res1 = arr1.Length > 1 ? string.Join(";", arr1.Take(arr1.Length)) : instr.DoorClosingSign;
                            if (willLockCell.Contains(res1) == false)
                            {

                                string nextLoced = res1;
                                int chukuConveyorStart1 = nextLoced.IndexOf(strIntersection);
                                if (chukuConveyorStart1 > 0)
                                {
                                    nextLoced = nextLoced.Substring(0, chukuConveyorStart1);
                                }
                                //willLockCell += nextLoced;
                                nextLoced = await examineEndDestion(rmsTasks, nextLoced);
                                willLockCell += $";{nextLoced}";
                            }
                        }
                        #endregion



                    }
                    #endregion

                    #region  取出自己车锁定的所有货位
                    // ========== KingKUn 1.0 Step6：PathAndLock（锁冲突/预走/挡车避让） ==========
                    LogSendPipelinePhase(instr, SendPipelinePhase.PathAndLock, "willLock / blockers");
                    var lockedCount = await cellCommonRepository.GetCurLayerLockedCell(fz, willLockCell, instr.rms_no);// rmsDevice.DeviceNo
                    #endregion

                    #region    1.预走逻辑 路径有被其他车辆锁定的货位, 清除空闲车锁，否则，等待   走不了全程 走一部分  (需要测试) (LJ3 删除预走 逻辑)
                    if (lockedCount.Count() > 0)
                    {
                        //汇总到能不能走到关键点 cannotGotoEndButCanTryMoveLittle  占着锁定货位的车号
                        var otherVeh = lockedCount.Select(a => a.run_status_rms).Distinct().ToList();

                        foreach (var veh in otherVeh)
                        {
                            #region  排除自己车
                            if (veh == instr.rms_no)
                            {
                                continue;
                            }
                            #endregion

                            #region   解锁当前空闲车,锁定未释放干净的位置 立即返回
                            //通过车号取出 当前车的任务  统计数量
                            // ========== KingKUn 1.0 Step3：原写法 ==========
                            // var vehTaskCount = await irmstaskRepository.GetRmsTaskFromNo(veh);
                            var vehTaskCount = await ResolveTasksByRmsNoAsync(veh);
                            if (vehTaskCount.Count() == 0)
                            {
                                //解锁当前所有空闲车锁定的货位
                                await cellCommonRepository.UpdateRunStatusRms(veh);
                                _logger.LogInformation(1, "小任务发送当前车没任务解锁***车号：" + veh.ToString());
                                return;
                            }
                            #endregion

                            //其他车锁定的货位  跟 当前车 有交集 当前车等着
                            waitOtherVeh.Add(veh.ToString());
                        }


                        //Update KUn 6.0 升级发送校验 原来注释一直变数据库会频繁更新
                        //var UpdateRemark = "待发送指令，路径有被其他车辆锁定的货位";
                        var UpdateRemark = "待发送指令，路径有被其他车辆锁定的货位：" + lockedCount.Count.ToString() + "个";
                        //Update KUn 100.0 新增傻逼 分重复提示
                        TempRemark = UpdateRemark;

                        cannotGotoEndButCanTryMoveLittle = true;
                        moveLittleMessage.Append(UpdateRemark);//Append("路径上有其他车辆锁定的货位，且该车有任务。")
                    }
                    #endregion

                    #region 检测其他车的坐标，如果有车阻挡，则生成避让任务   走不了全程 走一部分
                    // cannotGotoEndButCanTryMoveLittle 汇总到能不能走到关键点  其他车坐标
                    //var allVehicles = await rmsvehiclesRepository.GetRMSVehicleList();

                    //Update  KUn 4.0 检查当前层的车
                    // ========== KingKUn 1.0 Step3：原写法 ==========
                    // var allVehicles = await rmsvehiclesRepository.GetCurrentLayerRmsVehicle(rmsVehicle.current_layer);
                    var allVehicles = await ResolveLayerVehiclesAsync(rmsVehicle.current_layer);
                    foreach (var veh in allVehicles)
                    {
                        #region 剔除自己
                        if (veh.rms_id == rmsVehicle.rms_id)
                        {
                            continue;
                        }
                        #endregion

                        if (willLockCell.Contains(veh.current_cell))
                        {

                            #region    1.路径是没有换层的车 return
                            //防止换层生成避让任务
                            string ChangeLayer = com.GetDictValue("ChangeLayer");
                            if (veh.current_cell.Substring(2).Contains(ChangeLayer))
                            {
                                var UpdateRemark = "路径上有其他车辆在换层。车号：" + veh.rms_name;
                                if (!string.Equals(instr.remark, UpdateRemark))
                                {
                                    instr.remark = UpdateRemark;
                                    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    return;
                                }
                            }
                            #endregion 


                            #region  2.判断当前车是不是同层 Update KUn 4.0
                            if (veh.current_layer != rmsVehicle.current_layer)
                            {
                                continue;
                            }
                            #endregion
                            #region 注释
                            //if (!string.Equals(YpdateRemark, instr.remark))
                            //{
                            //    instr.remark = YpdateRemark;
                            //    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            //}
                            #endregion
                            #region  2.如果该车没有任务  空闲车，生成避让任务 return
                            // ========== KingKUn 1.0 Step3：原写法 ==========
                            // var vehTaskCount = await irmstaskRepository.GetRmsTask(veh);
                            var vehTaskCount = await ResolveTasksByVehicleAsync(veh);
                            if (vehTaskCount?.Any() == false && vehTaskCount.Count == 0)
                            {
                                #region  IdleRmsEvasionTask 空车避让 生成避让大任务
                                //var re = await biRang.IdleRmsEvasionTask(rmsTasks, veh.rms_name);
                                //Update KUn 5.0 升级避让选点
                                var re = await biRang.IdleRmsEvasionTask(rmsTasks, veh.rms_name, instr.start_cell, instr.end_cell, instr.locked_cell);
                                if (re == true)
                                {
                                    //_logger.LogInformation("DealInstrWithStatus_Send****发送任务时候有车阻挡****" + veh.rms_name + "被动生成避让任务。阻挡了任务" + instr.pallet_barcode + "起点：" + instr.start_cell + "-终点：" + instr.end_cell);

                                    _logger.LogInformation("DealInstrWithStatus_Send****发送任务时候有车阻挡****{veh_rms_name}被动生成避让任务。阻挡了任务{instr_pallet_barcode}起点：{instr_start_cell}-终点：{instr_end_cell}",
                                                            veh.rms_name, instr.pallet_barcode, instr.start_cell, instr.end_cell);
                                    return;
                                }
                                else
                                {
                                    instr.remark += ",且无法避让。";
                                    //出库终点
                                    //string strChuKuCellCode = intZ switch
                                    //{
                                    //    1 => command.OneLayerChukuCellCode,
                                    //    2 => command.TwoLayerChukuCellCode,
                                    //    3 => command.ThreeLayerChukuCellCode,
                                    //    4 => command.FourLayerChukuCellCode,
                                    //    _ => ""
                                    //};
                                    //string strChuKuCellCode = intZ switch
                                    //{
                                    //    1 => com.GetDictValue("OneLayerChukuCellCode"),
                                    //    2 => com.GetDictValue("TwoLayerChukuCellCode"),
                                    //    3 => com.GetDictValue("ThreeLayerChukuCellCode"),
                                    //    4 => com.GetDictValue("FourLayerChukuCellCode"),
                                    //    _ => ""
                                    //};
                                    string strChuKuCellCode = (intZ switch
                                    {
                                        1 => com.GetDictValue("OneLayerChukuCellCode"),
                                        2 => com.GetDictValue("TwoLayerChukuCellCode"),
                                        3 => com.GetDictValue("ThreeLayerChukuCellCode"),
                                        4 => com.GetDictValue("FourLayerChukuCellCode"),
                                        _ => null
                                    }) ?? "none";

                                    //极端特殊情况 veh.current_cell !=
                                    if (strChuKuCellCode.Contains(veh.current_cell.ToString()))
                                    {
                                        #region  日志
                                        //string Message = veh.rms_name + "位置：" + veh.current_cell + "无法避让2。阻挡了任务" + instr.pallet_barcode + "起点：" + instr.start_cell + "-终点：" + instr.end_cell;

                                        //_logger.LogInformation("DealInstrWithStatus_Send****发送任务时候无法避让****" + Message);


                                        _logger.LogInformation("DealInstrWithStatus_Send****发送任务时候无法避让****{rms_name}位置：{current_cell}无法避让2。阻挡了任务{instr_pallet_barcode}起点：{instr_start_cell}-终点：{instr_end_cell}",
                                                               veh.rms_name, veh.current_cell, instr.pallet_barcode, instr.start_cell, instr.end_cell);

                                        #endregion

                                        #region 如果起点是充电桩，阻挡了新的充电任务，则生成去远处的任务
                                        if (autoBettey.CellIsBatteyLocat(veh.current_cell) == true)
                                        {
                                            //充电任务也是条码等于车号
                                            if (instr.pallet_barcode == instr.rms_no.ToString())
                                            {

                                                #region 插入充放避让任务
                                                var boolrt = await autoBettey.AutomaticChargingAvoidanceAsync(veh, intZ);
                                                //if (boolrt)
                                                //{
                                                //}
                                                #endregion
                                            }
                                        }
                                        #endregion
                                    }
                                }

                                //空闲车插入避让任务 返回
                                return;
                                #endregion
                            }

                            #endregion

                            //Update KUn 5.0 增加备注提示
                            var YpdateRemark = "路径上有其他车辆。车号：" + veh.rms_name;

                            //Update KUn 100.0备注部分新想法
                            TempRemark = YpdateRemark;


                            cannotGotoEndButCanTryMoveLittle = true;
                            moveLittleMessage.Append(YpdateRemark);//.Append("发送途中有其他车辆，且有任务，本车没有避让任务。")
                            waitOtherVeh.Add(veh.rms_name.ToString());
                        }
                    }
                    #endregion

                    #region   必须 判断送货任务，如果经过的有货位有货，则不发送 （多锁了一个货位，这个货位不检测有货）
                    if (rmsTasks.status >= 3)
                    {
                        //willLockCell一般会多锁一个货位，但边缘位置不会。不检测终点货位后面的其他货位是否有货
                        var checkGoodsCellLength = willLockCell.IndexOf(instr.end_cell) + instr.end_cell.Length;
                        var checkGoodsCell = willLockCell.Substring(0, checkGoodsCellLength);
                        int startCellIndex = checkGoodsCell.IndexOf(instr.start_cell);
                        if (startCellIndex >= 0)
                        {
                            // 从 instr.start_cell 开始截取字符串，移除之前的所有内容
                            checkGoodsCell = checkGoodsCell.Substring(startCellIndex);
                        }
                        var haveGoodCount = await cellCommonRepository.SelecthaveGoodCount(checkGoodsCell, instr.start_cell);
                        if (haveGoodCount.Count > 0)
                        {
                            //Update KUn 3.0
                            if (!string.IsNullOrEmpty(instr.remark) && instr.remark.Contains("货位有货，不能发送"))
                            {
                                return;
                            }

                            StringBuilder sw = new();
                            foreach (var ce in haveGoodCount)
                            {
                                sw.Append(ce.cell_code).Append(";");
                            }
                            sw.Append("货位有货，不能发送。");
                            //if (!sw.ToString().Equals(instr.remark))//||  (instr.remark ==null && !instr.remark.Contains("货位有货，不能发送"))
                            //{
                            //    if (instr.remark != null && instr.remark.Contains("货位有货，不能发送"))
                            //    {
                            //        return;
                            //    }
                            //    else
                            //    {
                            //        if (instr.instructions_level != 910)
                            //        {
                            //            instr.remark = sw.ToString();
                            //            //com.RouteHaveGood
                            //            instr.instructions_level = com.RouteHaveGood;
                            //            await rmsInstructionsRepository.UpdateRmsInstrRemakAndTaskLevel(instr);
                            //        }

                            //    }

                            //}
                            //update KUn 3.0
                            if (instr.instructions_level != com.RouteHaveGood)
                            {
                                instr.remark = sw.ToString();
                                instr.instructions_level = com.RouteHaveGood;
                                await rmsInstructionsRepository.UpdateRmsInstrRemakAndTaskLevel(instr);
                            }
                            return;
                        }
                    }
                    #endregion

                    #region 3.如果在特定条件下，不能走到终点，可以尝试先走到关键点，不能使用 willLockCell，要使用 instr.LockedCell 预先走  走不了全程 走一部分  
                    //蠕动模式 只能是出库任务进行蠕动
                    if (cannotGotoEndButCanTryMoveLittle == true)
                    {
                        //if (deathLock)

                        if (waitOtherVeh?.Any() == true)
                        {
                            //Update KUn 5.0 bug 一直变 一直修改表
                            //var UpdateRemark = "。送货终点在特殊位置，且该区域有其他四向车，请等待。有" + waitOtherVeh.Count() + "辆，" + waitOtherVeh[0];

                            //Update KUn 100.0备注部分新想法
                            var UpdateRemark = "。送货终点在特殊位置，且该区域有其他四向车，请等待。有" + waitOtherVeh.Count() + "辆，" + waitOtherVeh[0];
                            if (TempRemark is { } && TempRemark.Contains("路径上有其他车辆。"))
                            {
                                TempRemark = TempRemark + UpdateRemark;
                            }
                            else
                            {
                                TempRemark = UpdateRemark;
                            }



                            if (!string.Equals(instr.remark, UpdateRemark))
                            {
                                //if (rmsTasks.origin_pallet_barcode != null)
                                //{

                                if (waitOtherVeh?.Any() == true
                                    && int.TryParse(waitOtherVeh[0]?.ToString(), out int waitOtherVehId)
                                    && await irmstaskRepository.SelecTaskByPalletBarcode(rmsTasks.origin_pallet_barcode) is var anotherTask
                                    && anotherTask?.FirstOrDefault() is var firstTask
                                    && firstTask?.Rms_Id is int anotherRmsId
                                    && waitOtherVehId == anotherRmsId
                                    && anotherRmsId != instr.rms_no)
                                {
                                    deathLock = false;
                                }





                                //1.
                                //var anotherTask = await irmstaskRepository.SelectAnotherAvoid(rmsTasks.origin_pallet_barcode);
                                //var anotherTask = await irmstaskRepository.SelecTaskByPalletBarcode(rmsTasks.origin_pallet_barcode);


                                //if (Convert.ToInt32(waitOtherVeh[0]) == anotherTask?.First().Rms_Id && anotherTask?.First().Rms_Id !=instr.rms_no)
                                //{
                                //    deathLock = false;
                                //}
                            }
                            else
                            {
                                var anotherTask = await irmstaskRepository.SelectAnotherAvoid(rmsTasks.pallet_barcode);

                                if (anotherTask.Count != 0)
                                {
                                    if (Convert.ToInt32(waitOtherVeh[0]) == anotherTask?.FirstOrDefault().Rms_Id && anotherTask?.FirstOrDefault().Rms_Id != instr.rms_no)
                                    {
                                        deathLock = false;
                                    }
                                }


                            }
                                if (deathLock)
                                {
                                    moveLittleMessage.Append(UpdateRemark);
                                    //instr.remark = UpdateRemark;
                                    //await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                }
                            //}
                        }

                        if (deathLock)
                        {



                            // KingKUn 1.0 Step8.1：与门控同用 motionStatus（旧：devinfo.MotionStatus）
                            // if (devinfo.MotionStatus != 0)
                            if (motionStatus != 0)
                            {
                                return;
                            }
                                    

                            //////移库任务等着  避让任务也不蠕动
                            //if (rmsTasks.task_kind == 2 && instr.run_fast != 1 && rmsTasks.task_kind < 90 && needCheckStartOrEndHaveCar && instr.MoreThan20 == 0)
                            //{
                            //    var re = await preProcessing.TryPrePorcessingMugui(instr);
                            //    if (re == false)
                            //    {
                            //        //取出满足条件的预先走的点  最少5个
                            //        re = await preProcessing.TryPrePorcessingChukuArea(instr);
                            //    }
                            //}
                            ////可以考虑拆分指令
                            //if ((!instr.remark.ToString().Contains("可以考虑拆分指令") && instr.remark.ToString() == "-") && !string.Equals(instr.remark, moveLittleMessage.ToString()))
                            //Update KUn 100.0
                            if (!string.Equals(instr.remark, TempRemark.ToString()))
                            {
                                //add for hand 20260807  纯规避人手动把车从层间线开到 环
                                //if ("01-16-22;".Contains(instr.start_cell) && intCurDirectionValue > 2)
                                //{
                                //    if (instr.run_fast != 1 && rmsTasks.task_kind < 90 && instr.MoreThan20 == 0)
                                //    {
                                //        var re = await preProcessing.TryPrePorcessingMugui(instr);
                                //        if (re == false)
                                //        {
                                //            re = await preProcessing.TryPrePorcessingChukuArea(instr);

                                //            if (re)
                                //            {
                                //                _logger.LogInformation(1, "车在安全门必经之路被迫蠕动，车号：" + instr.rms_no.ToString() + "条码：" + instr.pallet_barcode);
                                //                return;
                                //            }
                                //        }
                                //    }
                                //}
                                //instr.remark = moveLittleMessage.ToString();
                                //Update KUn 100.0
                              
                                var listCell = await cellCommonRepository.SelectCellLockedExceptSelf(instr.rms_no);
                                var zhijiaoPoint = com.GetDictValue("直角节点");
                                // KingKUn 1.0 Step8.1：旧 devinfo.MotionStatus == 0 → motionStatus == 0
                                if (listCell.Count > 2 && (zhijiaoPoint.Contains(instr.start_cell) || zhijiaoPoint.Contains(instr.end_cell) || "2,29".Contains(instr.start_cell.Substring(6))) && motionStatus == 0 && (rmsVehicle.current_cell == instr.end_cell || rmsVehicle.current_cell == instr.start_cell))
                                {

                                    //Update KUn 5.0 车发不下去的时候 锁定范围很大的  把锁释放了
                                    //await cellCommonRepository.UpdateRunStatusRms(instr.rms_no);
                                    string strCellLockedKUn = instr.start_cell;
                                    strCellLockedKUn += "01-06-02;01-06-29;02-06-02;02-06-29;03-06-02;03-06-29";
                                    await cellCommonRepository.UpdateRunStatusRmsKun(instr.rms_no, strCellLockedKUn);
                                    _logger.LogInformation(1, "送货任务终点发现有车在终点送货站台，当前任务不能执行，释放多锁的路径，车号：" + instr.rms_no.ToString());
                                }
                                instr.remark = TempRemark.ToString();
                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                //if ("01-35-29,02-35-29,01-35-22,02-35-22".Contains(instr.start_cell) && rmsTasks.status ==1 && instr.task_kind ==1&& "01-35-17,02-35-17,01-35-20,02-35-20".Contains(instr.end_cell))
                                if ("01-16-22;01-16-20;03-16-22;03-16-20;01-35-29,03-35-29,01-35-22,03-35-22".Contains(instr.start_cell) && rmsTasks.status == 1 && instr.task_kind == 1 && "01-16-17;01-16-20;03-16-17;03-16-20;01-35-17,03-35-17,01-35-20,03-35-20".Contains(instr.end_cell))
                                {
                                    await rmsInstructionsRepository.DeleteInstructionTask(instr.task_no);
                                    return;
                                }
                                //Update KUn 6.0 安全门急停车停在安全门人手动会把车堵死 增加个补丁 只有空车能计算
                                if (instr.ifPassDoor == "on" && SafetyDoorPoint.Contains(instr.start_cell) && rmsTasks.status == 1)
                                {
                                    await rmsInstructionsRepository.DeleteInstructionTask(instr.task_no);
                                    _logger.LogInformation(1, "过门任务被堵住了，删除小任务重新算路,大任务号：" + instr.task_no.ToString() + "****车号：" + instr.rms_no.ToString() + "****条码：" + instr.pallet_barcode.ToString());
                                    return;
                                }

                            }

                            return;
                        }

                    }
                    #endregion



                    #region 再次查看状态  600  和 900以上的
                    //取出当前任务号对应的大任务
                    var _checkRmsTaskStatus = await irmstaskRepository.GetRMSTaskNoAlreadyExist(instr.task_no);
                    var checkRmsTaskStatus = _checkRmsTaskStatus.FirstOrDefault();

                    if (checkRmsTaskStatus != null)
                    {
                        //任务状态是600的是变更任务  对应的状态
                        if (checkRmsTaskStatus.status == 600)
                        {
                            var updateRemark = "变更车辆中，不能发送";
                            if (!string.Equals(updateRemark, instr.remark))
                            {
                                instr.remark = updateRemark;
                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            }

                            return;
                        }
                        //900 是取消  999 是完成
                        if (checkRmsTaskStatus.status >= 900)
                        {
                            var updateRemark = "任务状态大于等于900，处于特殊状态，请等待。";
                            if (!string.Equals(updateRemark, instr.remark))
                            {
                                instr.remark = updateRemark;
                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            }

                            return;
                        }
                    }
                    #endregion

                    #region   如果brBack字段的值大于3， 说明当前任务已经避让多次了  这时候需要让当前车等待30S在进行避让
                    if (rmsTasks != null && rmsTasks.br_back != null)
                    {
                        if (rmsTasks.br_back > 3)
                        {
                            if (rmsTasks.start_time == null)
                            {
                                rmsTasks.start_time = DateTime.Now;
                                await irmstaskRepository.updateRmsStartTime(Convert.ToInt32(rmsTasks.Task_no), DateTime.Now);
                                return;
                            }
                            //TimeSpan diff = TimeSpan.Zero;
                            //DateTime currentTime = DateTime.Now;
                            //diff = (TimeSpan)(currentTime - rmsTasks.start_time);
                            DateTime currentTime = DateTime.Now;
                            TimeSpan diff = currentTime - rmsTasks.start_time.Value;
                            if (diff.TotalSeconds < 30)
                            {
                                var UpdateRemark = "发生了多次重复避让，本次指令需要等待30秒再发送";
                                if (!string.Equals(UpdateRemark, instr.remark))
                                {
                                    instr.remark = UpdateRemark;
                                    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                }
                                return;
                            }
                        }
                    }
                    #endregion

                    #region 发送之前，还要再查一次锁定货位和车位置
                    _logger.LogInformation(1, "lockedCellCount1****发送日志***");
                    var lockedCellCount1 = await cellCommonRepository.SelectnewRouteLockedCount(willLockCell, instr.rms_no);
                    var waitOtherRmsCount1 = await rmsvehiclesRepository.GetwaitOtherRmsNo(willLockCell, instr.rms_no);
                    if (lockedCellCount1.Count() > 0 || waitOtherRmsCount1.Count() > 0)
                    {
                        var UpdateRemark = "路径上有其他车辆";
                        if (lockedCellCount1.Count > 0)
                        {
                            UpdateRemark = "路径上有其他车辆，车号：" + lockedCellCount1.FirstOrDefault().run_status_rms + "途中有其他车锁定位置" + lockedCellCount1.FirstOrDefault().run_status_rms + ",等待该车辆避让或离开。" + "检查的位置：" + lockedCellCount1.FirstOrDefault().cell_code;

                            //update KUn 4.0  子轨车挨车
                            if (lockedCellCount1.FirstOrDefault()?.cell_code is { })
                            {
                                string lockedCellDeathStr = lockedCellCount1.FirstOrDefault().cell_code;
                                var locedCellDeath = com.GetCellFromZXY(lockedCellDeathStr);
                                var onlyLocedCellDeath = com.GetCellFromZXY(rmsVehicle.current_cell);
                                if (instr.locked_cell.Contains(lockedCellDeathStr) && onlyLocedCellDeath.cell_type == 10 && locedCellDeath.cell_type == 10)
                                {
                                    if (Math.Abs(locedCellDeath.f_y - onlyLocedCellDeath.f_y) == 1 || Math.Abs(locedCellDeath.f_x - onlyLocedCellDeath.f_x) == 1)
                                    {
                                        UpdateRemark = "路径上有其他车辆，车号：" + lockedCellCount1.FirstOrDefault().run_status_rms + "。途中有其他车锁定位置" + lockedCellCount1.FirstOrDefault().run_status_rms + ",等待该车辆避让或离开。" + "检查的位置：" + lockedCellCount1.FirstOrDefault().cell_code;
                                    }
                                }
                            }

                        }
                        else
                        {
                            UpdateRemark = "路径上有其他车辆，车号：" + waitOtherRmsCount1.FirstOrDefault().rms_id + "起点或终点有其他车辆" + waitOtherRmsCount1.FirstOrDefault().rms_id + ",等待该车辆避让或离开。" + "检查的位置：" + waitOtherRmsCount1.FirstOrDefault().current_cell;

                            //update KUn 4.0  子轨车挨车
                            if (waitOtherRmsCount1.FirstOrDefault()?.current_cell is { })
                            {
                                string lockedCellDeathStr = waitOtherRmsCount1.FirstOrDefault().current_cell;
                                var locedCellDeath = com.GetCellFromZXY(lockedCellDeathStr);
                                var onlyLocedCellDeath = com.GetCellFromZXY(rmsVehicle.current_cell);
                                if (instr.locked_cell.Contains(lockedCellDeathStr) && onlyLocedCellDeath.cell_type == 10 && locedCellDeath.cell_type == 10)
                                {
                                    if (Math.Abs(locedCellDeath.f_y - onlyLocedCellDeath.f_y) == 1 || Math.Abs(locedCellDeath.f_x - onlyLocedCellDeath.f_x) == 1)
                                    {
                                        UpdateRemark = "路径上有其他车辆，车号：" + waitOtherRmsCount1.FirstOrDefault().rms_id + "。起点或终点有其他车辆" + waitOtherRmsCount1.FirstOrDefault().rms_id + ",等待该车辆避让或离开。" + "检查的位置：" + waitOtherRmsCount1.FirstOrDefault().current_cell;
                                    }
                                }
                            }
                        }
                        //var UpdateRemark = "路径上有其他车辆，车号：" + waitOtherRmsCount1?.FirstOrDefault().rms_id + "。起点或终点有其他车辆" + waitOtherRmsCount1?.FirstOrDefault().rms_id + ",等待该车辆避让或离开。" + "检查的位置：" + waitOtherRmsCount1?.FirstOrDefault().current_cell;
                        if (!string.Equals(instr.remark, UpdateRemark))
                        {
                            //instr.remark = "锁定货位有其他车，或有车在路线上" + waitOtherRmsCount.First().rms_id+;
                            instr.remark = UpdateRemark;
                            await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        }
                        _logger.LogInformation(1, "DealInstrWithStatus_Send****" + "发送时检测存在锁定****" + "rmsLockCell中查到其他情况，不能发送指令" + willLockCell);
                        return;
                    }
                    #endregion

                    #region  当前任务终点是轨道  并且是子轨道  任务步骤是  3的 要检测终点轨道有没有车  有车不能送

                    if (rmsTasks.status == 3 && instr.device_command_index < 3)
                    {
                        var checkCell = com.GetCellFromZXY(rmsTasks.End_Cell);
                        //是站台的
                        if (checkCell.cell_type == 10 && checkCell.double_fork == 1 && checkCell.cell_code_wms != null)
                        {
                            //检测当前站台有没有车
                            var cheackEndStation = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(checkCell.cell_code);
                            if (cheackEndStation.Count() > 0)
                            {
                                var UpdateRemark = "路径上有其他车辆，车号：" + cheackEndStation.FirstOrDefault().rms_id + "。起点或终点有其他车辆" + instr.rms_no;
                                if (!string.Equals(instr.remark, UpdateRemark))
                                {
                                    instr.remark = UpdateRemark;
                                    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    var listCell = await cellCommonRepository.SelectCellLockedExceptSelf(instr.rms_no);
                                    var zhijiaoPoint = com.GetDictValue("直角节点");
                                    // KingKUn 1.0 Step8.1：旧 devinfo.MotionStatus == 0 → motionStatus == 0
                                    if (listCell.Count >2 && (zhijiaoPoint.Contains(instr.start_cell)|| "2,29".Contains(instr.start_cell.Substring(6))) && motionStatus == 0 && (rmsVehicle.current_cell == instr.end_cell || rmsVehicle.current_cell == instr.start_cell))
                                    {
                                        //Update KUn 5.0 车发不下去的时候 锁定范围很大的  把锁释放了
                                        //await cellCommonRepository.UpdateRunStatusRms(instr.rms_no);
                                        string strCellLockedKun = instr.start_cell;
                                        strCellLockedKun += "01-06-02;01-06-29;02-06-02;02-06-29;03-06-02;03-06-29";
                                        await cellCommonRepository.UpdateRunStatusRmsKun(instr.rms_no, strCellLockedKun);
                                        _logger.LogInformation(1,"送货任务终点发现有车在终点送货站台，当前任务不能执行，释放多锁的路径，车号："+ instr.rms_no.ToString());
                                    }
                                   
                                }
                                return;
                            }
                        }
                    }


                    #endregion 

                    #region  检查下是否有其他指令已经发送，其他指令有已发送的指令不能在发  正常任务
                    //判断下当前指令是不是已经发送过了  发送过了不能再发
                    //  直行 +直行 的是 -1  和  0 所以不限制 其他的 是有>0 的小任务存在当前车就不能执行  
                    //排除避让任务    不能是充电任务   正常任务的
                    var otherAlreadSendCount = await rmsInstructionsRepository.HasBeenSend(instr.rms_no);
                    if (otherAlreadSendCount.Count > 0)
                    {
                        //var updateRemark = "已有其他指令已发送";
                        //if (!string.Equals(updateRemark, instr.remark))
                        //{
                        //    instr.remark = updateRemark;
                        //    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        //}

                        return;
                    }
                    #endregion

                }

                #region 存在当前车的避让任务  要等当前车把避让任务剩最后一条 
                //判断避让任务的小任务只要执行 小任务少于2条了 当前车就能走
                //判断当前任务类型不是100
                if (instr.CommandType != 100)
                {
                    //拿自己的条码查询有没有避让任务存在
                    var anotherAvoidTask = await irmstaskRepository.SelectAnotherAvoid(instr.pallet_barcode);
                    if (anotherAvoidTask.Count() > 0)
                    {
                        foreach (var av in anotherAvoidTask)
                        {
                            var avoidSmallTask = await rmsInstructionsRepository.SelectByTaskNo(av.Task_no);
                            if (avoidSmallTask?.Any() == true)
                            {
                                if ((avoidSmallTask.Count() < 2 && avoidSmallTask.FirstOrDefault().status >= 3) || avoidSmallTask.FirstOrDefault().status != 6)
                                {

                                }
                                else
                                {
                                    var UpdateRemark = "等待避让车释放点位中，或者避让车报警! 车号:" + av.Task_no.ToString();
                                    if (!string.Equals(UpdateRemark, instr.remark))
                                    {
                                        instr.remark = UpdateRemark;
                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    }
                                    return;
                                }
                            }
                        }
                    }
                }
                #endregion

                #region  检测取站台逻辑信号 （取货送货都要检测，小任务少于2条指令的时候进行判断）[特殊情况判断有车就生成避让任务]  当前任务最后2条小任务

                if (instr.device_command_index < 3 && needCheckStartOrEndHaveCar)
                {
                    #region 需要检测的货位组
                    WCSCELL checkCellG = null;
                    //小车导航去起点判断 大任务的起点位置 
                    if (rmsTasks.status == 1 || rmsTasks.status == 2)
                    {
                        checkCellG = com.GetCellFromZXY(rmsTasks.Start_cell);
                        //var checkCell1 = com.GetCellFromZXY(rmsTasks.Start_cell);


                    }
                    //小车导航去终点 判断终点货位
                    if (rmsTasks.status == 3)
                    {
                        checkCellG = com.GetCellFromZXY(rmsTasks.End_Cell);
                    }

                    #endregion
                    if (checkCellG == null && checkCellG?.cell_type == null)
                    {
                        return;
                    }
                    if (checkCellG != null && checkCellG?.cell_type != null)
                    {


                        if (checkCellG.cell_type == 1)
                        {
                            string checkCellCode1 = checkCellG.cell_code;
                            var sameGroupCells = com.allCell.Where(a => a.group_cell == checkCellG.group_cell && a.cell_code != checkCellG.cell_code).Select(a => a.cell_code).Distinct();
                            foreach (var c in sameGroupCells)
                            {
                                checkCellCode1 += ";" + c;
                            }
                            #region 2.小任务数小于2的情况  判断当前车去终点通道能不能去

                            var otherRmsHaveSameGateTask = await irmstaskRepository.GetAllTaskSameGroup(checkCellCode1);
                            var otherRmsHaveSameGateTaskRunning = otherRmsHaveSameGateTask.Where(a => a.Rms_Id != 0 && a.Rms_no != 0 && (a.status == 1 || a.status == 3)).ToList();

                            foreach (var item in otherRmsHaveSameGateTaskRunning)
                            {
                                if (item.Rms_no == instr.rms_no)
                                {
                                    continue;
                                }

                                var insTask = await rmsInstructionsRepository.GetRMSInstructionsByTaskNo(item.Task_no);
                                var RunTask = insTask.Where(a => a.status > 0).Count();

                                //查出当前大任务对应的小任务正在执行
                                var deviceInfo = cGetInfo.GetDeviceInfo(item.Rms_Id);
                                if (RunTask > 0 || deviceInfo.MotionStatus == 1)
                                {
                                    //需要判断当前不是直行+ 直行
                                    if (string.Equals(instr.Cache_locked_cell, "-") && string.Equals(instr.Cache_end_cell, "-"))//string.IsNullOrEmpty(instr.Cache_locked_cell) && string.IsNullOrEmpty(instr.Cache_end_cell)
                                    {

                                        if (item.status == 1)
                                        {
                                            if (checkCellCode1.Contains(item.Start_cell))
                                            {
                                                //问题
                                                var updateRemark = "有其他车正在去往当前起点通道!";
                                                if (instr != null && !(instr.remark?.Contains(updateRemark) ?? false))
                                                {
                                                    instr.remark += updateRemark;
                                                    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                }

                                                return;
                                            }
                                        }
                                        else if (item.status == 3)
                                        {
                                            if (checkCellCode1.Contains(item.End_Cell))
                                            {
                                                //Update KUn 5.0 做差值 小于2 升级
                                                int intOtherY =Convert.ToInt32( item.End_Cell.Substring(6));
                                                int intSelfY =Convert.ToInt32(checkCellG.cell_code.Substring(6));
                                                if (Math.Abs(intOtherY- intSelfY)<2)
                                                {
                                                    var updateRemark = "有其他车正在去往当前终点通道!";
                                                    if (!(instr.remark?.Contains(updateRemark) ?? false))
                                                    {
                                                        instr.remark += updateRemark;
                                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                    }

                                                    return;
                                                }
                                                
                                            }
                                        }
                                    }
                                }
                            }
                            #endregion

                        }
                        else
                        {//如果是货位，将同组货位都考虑，否则，只考虑要检查的位置
                            string checkCellCode = checkCellG.cell_code;

                            #region  去站台 去后 或者送货的 作输送线检测判断
                            //1.先去出当前去的站台号
                            var checkStation = checkCellG.cell_code_wms;
                            if (!string.IsNullOrEmpty(checkStation))
                            {
                                if (Convert.ToInt32(checkStation.Substring(0, 1)) != 4 && Convert.ToInt32(checkStation.Substring(1, 1)) != 5)
                                {
                                    //1.去送货的情况   
                                    //任务类型 是出库   并且 当前 任务步骤 ==3 
                                    //2.去取货的情况
                                    //任务类型是入库   并且步骤 ==1 

                                    var device = await deviceRepository.GetDevice(checkStation);
                                    if (device.Parameter.TryGetValue("connection", out var c))
                                    {
                                        var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                                        var connection = default(IDeviceConnection);
                                        connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{c}")) as IDeviceConnection;
                                        var response = await connection.Read(checkStation).ContinueWith(t => (t.Exception as object) ?? t.Result, cancellationToken);

                                        var data = response == null ? null : await driver.DecodeInput(device, response as byte[]);

                                        if (data != null)
                                        {
                                            #region 输送机 和 站台部分的检测
                                            //   string strState = checkStationinfo.Data.Value<string>("state");
                                            string strState = data.Value<string>("state");
                                            //取出sensor
                                            //  string strSensor = checkStationinfo.Data.Value<string>("sensor");
                                            // string strSensor = data.Value<string>("sensor");
                                            string strSensor = data["raw"].Value<string>("sensor");

                                            int faultCode1 = Convert.ToInt32(strSensor);

                                            //int[] bits1 = new int[8];
                                            //for (int i = 1; i < 8; i++)
                                            //{
                                            //    int shift = i;
                                            //    int mask = 1 << shift;
                                            //    bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
                                            //}

                                            int[] bits1 = new int[8];

                                            // 从0开始循环，正确获取每一位
                                            for (int i = 0; i < 8; i++)
                                            {
                                                int mask = 1 << i;  // 使用i作为位移量，从0开始
                                                bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
                                            }

                                            //int intCheckStation = Convert.ToInt32(checkStation);
                                            //if (Convert.ToInt32(intCheckStation) == 15101)
                                            //{
                                            //    string kk = "";
                                            //}

                                            //3.任务步骤是1的 起点是 checkStation   取货判断
                                            if (rmsTasks.status == 1 && instr.end_cell == checkCellG.cell_code)
                                            {
                                                //取货判断  1.起点有货  2.输送机报警
                                                //if (Convert.ToInt32(strState) > 30)
                                                //{
                                                //    instr.remark = "取货起点输送线报警,输送线号:" + checkStation;
                                                //    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                //    return;
                                                //}
                                                //有货检测
                                                if (bits1[0] != 1)
                                                {
                                                    var UpdateRemark = "取货起点输送线无货，请人工确认,输送线号:" + checkStation;
                                                    if (!string.Equals(UpdateRemark, instr.remark))
                                                    {
                                                        instr.remark = UpdateRemark;
                                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                    }
                                                    cannotGotoEndButCanTryMoveLittle = true;
                                                    return;
                                                }
                                                //.1允许取货
                                                if (bits1[1] != 1)
                                                {
                                                    var UpdateRemark = "取货起点输送线不允许取货,请电器屏幕查看原因,输送线号:" + checkStation;
                                                    if (!string.Equals(UpdateRemark, instr.remark))
                                                    {
                                                        instr.remark = UpdateRemark;
                                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                    }
                                                    cannotGotoEndButCanTryMoveLittle = true;
                                                    return;
                                                }

                                            }

                                            //4.任务步骤是3的  任务终点是checkStation 送货判断
                                            if (rmsTasks.status == 3 && instr.end_cell == checkCellG.cell_code)
                                            {

                                                var logicGoods = await cellCommonRepository.SelectCellIsdelete(instr.end_cell);
                                                if (logicGoods != null)
                                                {
                                                    var UpdateRemark = "送货终点输送线逻辑有货,请等待,输送线号:" + checkStation;
                                                    if (!string.Equals(UpdateRemark, instr.remark))
                                                    {
                                                        instr.remark = UpdateRemark;
                                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                    }
                                                    return;
                                                }
                                                //取货判断  1.起点有货  2.输送机报警
                                                //if (Convert.ToInt32(strState) > 30)
                                                //{
                                                //    instr.remark = "取货起点输送线报警,输送线号:" + checkStation;
                                                //    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                //    return;
                                                //}
                                                //有货检测
                                                if (bits1[0] == 1)
                                                {
                                                    var UpdateRemark = "送货终点输送线有货,请等待,输送线号:" + checkStation;
                                                    if (!string.Equals(UpdateRemark, instr.remark))
                                                    {
                                                        instr.remark = UpdateRemark;
                                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                    }
                                                    return;
                                                }

                                                //.3允许放货
                                                if (bits1[3] != 1)
                                                {
                                                    var UpdateRemark = "放货终点输送线不允许放货,请电器屏幕查看原因,输送线号:" + checkStation;
                                                    if (!string.Equals(UpdateRemark, instr.remark))
                                                    {
                                                        instr.remark = UpdateRemark;
                                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                                    }
                                                    return;
                                                }
                                            }

                                            #endregion
                                        }
                                        else
                                        {
                                            var updateRmeark = "PLC连接断开请检查输送线:" + checkStation;
                                            if (!string.Equals(updateRmeark, instr.remark))
                                            {
                                                instr.remark = updateRmeark;
                                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                            }

                                            return;
                                        }

                                    }
                                }
                            }

                            #endregion
                        }



                        #region  去站台 去后 或者送货的 作输送线检测判断
                        ////1.先去出当前去的站台号
                        //var checkStation = checkCell.cell_code_wms;
                        //if (!string.IsNullOrEmpty(checkStation))
                        //{
                        //    if (Convert.ToInt32(checkStation.Substring(0, 1)) != 4)
                        //    {
                        //        //1.去送货的情况   
                        //        //任务类型 是出库   并且 当前 任务步骤 ==3 
                        //        //2.去取货的情况
                        //        //任务类型是入库   并且步骤 ==1 

                        //        // &&      d.Parameter.Value<string>(strCoord) == strStartCell
                        //        // var checkStationinfo = (await deviceRepository.GetDevices(DeviceType.Conveyor)).Where(d =>d.Id == checkStation).FirstOrDefault();
                        //        var device = await deviceRepository.GetDevice(checkStation);
                        //        if (device.Parameter.TryGetValue("connection", out var c))
                        //        {
                        //            var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                        //            var connection = default(IDeviceConnection);
                        //            connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{c}")) as IDeviceConnection;
                        //            var response = await connection.Read(checkStation).ContinueWith(t => (t.Exception as object) ?? t.Result, cancellationToken);

                        //            var data = response == null ? null : await driver.DecodeInput(device, response as byte[]);

                        //            if (data != null)
                        //            {
                        //                //   string strState = checkStationinfo.Data.Value<string>("state");
                        //                string strState = data.Value<string>("state");
                        //                //取出sensor
                        //                //  string strSensor = checkStationinfo.Data.Value<string>("sensor");
                        //                // string strSensor = data.Value<string>("sensor");
                        //                string strSensor = data["raw"].Value<string>("sensor");

                        //                int faultCode1 = Convert.ToInt32(strSensor);

                        //                //int[] bits1 = new int[8];
                        //                //for (int i = 1; i < 8; i++)
                        //                //{
                        //                //    int shift = i;
                        //                //    int mask = 1 << shift;
                        //                //    bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
                        //                //}

                        //                int[] bits1 = new int[8];

                        //                // 从0开始循环，正确获取每一位
                        //                for (int i = 0; i < 8; i++)
                        //                {
                        //                    int mask = 1 << i;  // 使用i作为位移量，从0开始
                        //                    bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
                        //                }

                        //                //int intCheckStation = Convert.ToInt32(checkStation);
                        //                //if (Convert.ToInt32(intCheckStation) == 15101)
                        //                //{
                        //                //    string kk = "";
                        //                //}

                        //                //3.任务步骤是1的 起点是 checkStation   取货判断
                        //                if (rmsTasks.status == 1 && instr.end_cell == checkCell.cell_code)
                        //                {
                        //                    //取货判断  1.起点有货  2.输送机报警
                        //                    //if (Convert.ToInt32(strState) > 30)
                        //                    //{
                        //                    //    instr.remark = "取货起点输送线报警,输送线号:" + checkStation;
                        //                    //    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        //                    //    return;
                        //                    //}
                        //                    //有货检测
                        //                    if (bits1[0] != 1)
                        //                    {
                        //                        instr.remark = "取货起点输送线无货，请人工确认,输送线号:" + checkStation;
                        //                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        //                        cannotGotoEndButCanTryMoveLittle = true;
                        //                        return;
                        //                    }
                        //                    //.1允许取货
                        //                    if (bits1[1] != 1)
                        //                    {
                        //                        instr.remark = "取货起点输送线不允许取货,请电器屏幕查看原因,输送线号:" + checkStation;
                        //                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        //                        cannotGotoEndButCanTryMoveLittle = true;
                        //                        return;
                        //                    }

                        //                }

                        //                //4.任务步骤是3的  任务终点是checkStation 送货判断
                        //                if (rmsTasks.status == 3 && instr.end_cell == checkCell.cell_code)
                        //                {
                        //                    //取货判断  1.起点有货  2.输送机报警
                        //                    //if (Convert.ToInt32(strState) > 30)
                        //                    //{
                        //                    //    instr.remark = "取货起点输送线报警,输送线号:" + checkStation;
                        //                    //    await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        //                    //    return;
                        //                    //}
                        //                    //有货检测
                        //                    if (bits1[0] == 1)
                        //                    {
                        //                        instr.remark = "送货终点输送线有货,请等待,输送线号:" + checkStation;
                        //                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        //                        return;
                        //                    }

                        //                    //.3允许放货
                        //                    if (bits1[3] != 1)
                        //                    {
                        //                        instr.remark = "放货终点输送线不允许取货,请电器屏幕查看原因,输送线号:" + checkStation;
                        //                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        //                        return;
                        //                    }
                        //                }
                        //            }
                        //            else
                        //            {
                        //                instr.remark = "PLC连接断开请检查输送线:" + checkStation;
                        //                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        //                return;
                        //            }

                        //        }
                        //    }
                        //}


                        #endregion
                    }
                }


                #endregion


                #region 特殊检测起点入库层间线区域没车当前 车才能去取货 Update KUn 4.0

                if (instr.device_command_index < 3 && needCheckStartOrEndHaveCar1)
                {
                    #region 需要检测的货位组
                    WCSCELL checkCellG = null;
                    //小车导航去起点判断 大任务的起点位置 
                    if (rmsTasks.status == 1 || rmsTasks.status == 2)
                    {
                        checkCellG = com.GetCellFromZXY(rmsTasks.Start_cell);
                    }
                    #endregion
                    if (checkCellG == null && checkCellG?.cell_type == null)
                    {
                        return;
                    }
                    if (checkCellG != null && checkCellG?.cell_type != null)
                    {


                        if (checkCellG.cell_type == 10 && checkCellG.double_fork ==1)
                        {
                            string checkCellCode1 = checkCellG.cell_code;
                            string checkCellCode2 =string.Empty;
                            var sameGroupCells = com.allCell.Where(a => a.group_cell == checkCellG.group_cell && a.cell_code != checkCellG.cell_code).Select(a => a.cell_code).Distinct();
                            foreach (var c in sameGroupCells)
                            {
                                checkCellCode2 = c;
                            }

                            var station1 = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(checkCellCode1);
                            if (station1 is { } && station1.Count() >0)
                            {
                                return;
                            }
                        }
                    }
                }


                #endregion








                #region 提升机换层任务发送时候需要先检测下进车条件 和 出车条件 
                // ========== KingKUn 1.0 Step6：SiteSignal（提升机/站台等现场信号） ==========
                LogSendPipelinePhase(instr, SendPipelinePhase.SiteSignal, "elevator in/out checks");
                //判断当前大任务得终点是提升机

                //判断当前任务的起点是提升机

                //取出提升机对应层
                string strCoord = $"coord{fz}";
                ////任务起点是提升机
                var sdeviceHoist = (await deviceRepository.GetDevices()).Where(d => d.Type == DeviceType.Elevator && (d.Parameter.Value<string>(strCoord) == instr.start_cell)).ToList();
                ////任务终点是提升机 
                var edeviceHoist = (await deviceRepository.GetDevices()).Where(d => d.Type == DeviceType.Elevator && (d.Parameter.Value<string>(strCoord) == instr.end_cell)).ToList();
                //1.取出提升机的状态  main 表
                //2.进车 判断.1楼层到位信号    .0提升机里无货  .2提升机允许四向车进入   层值和当前任务的层 比对   车进入提升机后层是1
                //3.出车  判断.1楼层到位信号  .3提升机允许四向车 出轿厢  层是当前任务的层


                bool deate = false;
                bool deateout = false;
                bool deatein = false;
                WCSCELL checkCelle = null;
                string checkStationel = string.Empty;
                //出车
                if (sdeviceHoist.Count() > 0)
                {
                    checkCelle = com.GetCellFromZXY(instr.start_cell);
                    checkStationel = checkCelle.cell_code_wms;
                    deate = true;
                    deateout = true;
                }
                //进车
                if (edeviceHoist.Count() > 0)
                {
                    checkCelle = com.GetCellFromZXY(instr.end_cell);
                    checkStationel = checkCelle.cell_code_wms;
                    deate = true;
                    deatein = true;
                }

                if (deate)
                {
                    var device = await deviceRepository.GetDevice(checkStationel);
                    if (device.Parameter.TryGetValue("connection", out var c))
                    {
                        var driver = Factory.CreateDriverInstance(device.Driver, serviceProvider);
                        var connection = default(IDeviceConnection);
                        connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{c}")) as IDeviceConnection;
                        var response = await connection.Read(checkStationel).ContinueWith(t => (t.Exception as object) ?? t.Result, cancellationToken);
                        var data = response == null ? null : await driver.DecodeInput(device, response as byte[]);
                        if (data != null)
                        {

                            string strState = data.Value<string>("state");
                            string strSensor = data["raw"].Value<string>("sensor");
                            int faultCode1 = Convert.ToInt32(strSensor);
                            int[] bits1 = new int[8];


                            // 从0开始循环，正确获取每一位
                            for (int i = 0; i < 8; i++)
                            {
                                int mask = 1 << i;  // 使用i作为位移量，从0开始
                                bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
                            }
                            //3.出车  判断.1楼层到位信号  .3提升机允许四向车 出轿厢  层是当前任务的层
                            if (deateout)
                            {
                                //层对准
                                if (bits1[1] != 1)
                                {
                                    var UpdateRemark = "不允许车出提升机,未到达目标层:" + checkStationel;
                                    if (!string.Equals(UpdateRemark, instr.remark))
                                    {
                                        instr.remark = UpdateRemark;
                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    }
                                    return;
                                }

                                //提升机允许四向车离开轿厢
                                //目标输送机是空闲
                                if (bits1[3] != 1)
                                {
                                    var UpdateRemark = "提升机不允许车离开:" + checkStationel;
                                    if (!string.Equals(UpdateRemark, instr.remark))
                                    {
                                        instr.remark = UpdateRemark;
                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    }
                                    return;
                                }

                            }
                            //2.进车 判断.1楼层到位信号    .0提升机里无货  .2提升机允许四向车进入   层值和当前任务的层 比对   车进入提升机后层是1
                            if (deatein)
                            {
                                if (bits1[0] == 1)
                                {
                                    var UpdateRemark = "提升机有货,不能进车:" + checkStationel;
                                    if (!string.Equals(UpdateRemark, instr.remark))
                                    {
                                        instr.remark = UpdateRemark;
                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    }
                                    return;
                                }

                                if (bits1[1] != 1)
                                {
                                    var UpdaReamrk = "不允许车出提升机,未到达目标层:" + checkStationel;
                                    if (!string.Equals(UpdaReamrk, instr.remark))
                                    {
                                        instr.remark = UpdaReamrk;
                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    }

                                    return;
                                }
                                //允许进车
                                //1.输送线和提升机阻挡都落下
                                //2.层对准了
                                //3.提升机空闲
                                //4.提升机没有超界
                                //5.提升机里无货，无车
                                //6.起点层输送机空闲不空闲
                                if (bits1[2] != 1)
                                {
                                    var UpdateRemark = "提升机不允许进车,层对准2无:" + checkStationel;
                                    if (!string.Equals(UpdateRemark, instr.remark))
                                    {
                                        instr.remark = UpdateRemark;
                                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                                    }
                                    return;
                                }
                            }
                        }
                        else
                        {
                            var UpdateRemar = "PLC连接断开请检查输送线:" + checkStationel;
                            if (!string.Equals(UpdateRemar, instr.remark))
                            {
                                instr.remark = UpdateRemar;
                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            }
                            return;
                        }
                    }
                }
                #endregion


                #region

                #endregion

                #region 车状态检测  增加限制 车回调情况不能发任务  
                //if (CurDeviceInfo.DeviceDisable == 1 )
                if (CurDeviceInfo.DeviceDisable == 1)
                {
                    var UpdateRemark = "当前车被禁用，当前任务不能发送!";
                    if (!string.Equals(UpdateRemark, instr.remark))
                    {
                        instr.remark = UpdateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;

                }


                //Update KUn 2.0 车回调时候不能下发任务
                if (CurDeviceInfo.CallBackStatus == 1)
                {
                    var UpdateRemark = "当前车正在回调，当前任务不能发送!";
                    if (!string.Equals(UpdateRemark, instr.remark))
                    {
                        instr.remark = UpdateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;
                }

                //Update KUn 空车去起点 不能带货 Update KUn 3.0
                if (CurDeviceInfo.SplitByte_0 == 1 && rmsTasks.status == 1)
                {
                    var UpdateRemark = "当前车是空车去起点任务，实际检测车有货!";
                    if (!string.Equals(UpdateRemark, instr.remark))
                    {
                        instr.remark = UpdateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }

                    return;
                }


                //直行+ 直行的情况
                if (!string.Equals(instr.Cache_locked_cell, "-") || !string.Equals(instr.Cache_end_cell, "-"))// !string.IsNullOrEmpty(instr.Cache_locked_cell) || !string.IsNullOrEmpty(instr.Cache_end_cell)
                {
                    //2.判断当前车状态  车状态不正常也不能发
                    if (CurDeviceInfo.FaultState == 0)
                    {
                        var UpdateRemark = "当前车报警!";
                        if (!string.Equals(UpdateRemark, instr.remark))
                        {
                            instr.remark = "当前车报警!";
                            await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                        }

                        return;
                    }
                }
                else
                {
                    if (string.Equals(instr.Cache_locked_cell, "-") && string.Equals(instr.Cache_end_cell, "-"))//string.IsNullOrEmpty(instr.Cache_locked_cell) && string.IsNullOrEmpty(instr.Cache_end_cell)
                    {
                        //2.判断当前车状态  车状态不正常也不能发 
                        //Update KUn 2.0
                        //if (CurDeviceInfo.MotionStatus == 1 || CurDeviceInfo.FaultState == 0)
                        if (CurDeviceInfo.MotionStatus == 1 || CurDeviceInfo.FaultState == 0)
                        {
                            var UpdateRemark = "当前车不空闲!";
                            if (!string.Equals(UpdateRemark, instr.remark))
                            {
                                instr.remark = UpdateRemark;
                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            }
                            return;
                        }
                    }
                    else
                    {
                        //2.判断当前车状态  车状态不正常也不能发
                        if (CurDeviceInfo.FaultState == 0)
                        {
                            var UpdateRemark = "当前车报警!";
                            if (!string.Equals(UpdateRemark, instr.remark))
                            {
                                instr.remark = "当前车报警!";
                                await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                            }

                            return;
                        }
                    }

                }

                #endregion



                #region 发送前锁定货位
                if (instr.device_command_index < 3)
                {
                    #region  发送前先释放货位 在锁定货位
                    //发送指令之前，将本车锁定的货位都释放
                    //RmsInstructionsScheduleEvent rmsLockedClearEvent = new RmsInstructionsScheduleEvent();
                    //rmsLockedClearEvent.EventName = "LockedClear";
                    //rmsLockedClearEvent.DeviceNo = Convert.ToInt32(rmsDevice.DeviceNo);
                    //rmsLockedClearEvent.current_cell = rmsVehicle.current_cell;
                    //rmsLockedClearEvent.willLockCell = willLockCell;
                    //// 切点事件   
                    //await commandBus.Trigger(rmsLockedClearEvent, cancellationToken);

                    //发送指令之前，将本车锁定上次锁定的货位都释放
                    if (instr.device_command_index ==2 && instr.LastLocked is { })
                    {
                        var lockedclear = await cellCommonRepository.UpdateRunStatusRmsCurrentCarExceptWillLocked(Convert.ToInt32(rmsDevice.DeviceNo), rmsVehicle.current_cell, instr.LastLocked);
                    }
                   
                    //  _logger.LogInformation(1,"发送任务先清除锁"+ willLockCell);
                    //var reInitialization = await cellCommonRepository.UpdateRunStatusRmsCurrentCar(Convert.ToInt32(rmsDevice.DeviceNo), rmsVehicle.current_cell);//, rmsVehicle.real_cell
                    ///LockedRunStatusRmsCurrentCar

                    //string[] lockCells = willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries);
                    if (willLockCell == null || willLockCell.Length == 0)
                    {
                        _logger.LogInformation(1, "DealInstrWithStatus_Send*****锁定****willLockCell****是0");
                        return;
                    }
                    var willLockCell1 = string.Join(';', willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries).Distinct());
                    //string[] lockCells = new HashSet<string>(willLockCell.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToArray();
                    string[] lockCells = new HashSet<string>(willLockCell1.Split(';', StringSplitOptions.RemoveEmptyEntries)).ToArray();
                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****锁定****lockCells****" + lockCells.Length.ToString());
                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****锁定****willLockCell****" + willLockCell.ToString());
                    if (lockCells.Length != 0)
                    {
                        // =====================================================================
                        // KingKUn 1.0 Step8：Send 加锁升序（与订阅 UnlockSorted 同序，治 1205）
                        // 【旧】按 willLock 数组出现顺序逐点 LockedRunStatusRmsUpdate
                        // 【新】UseCellLeaseLock → CellLeaseService.LockCellsSortedAsync
                        // =====================================================================
                        if (UseCellLeaseLock && CellLeaseService.UseSortedLock)
                        {
                            var deviceNo = Convert.ToInt32(rmsDevice.DeviceNo);
                            var (leaseOk, failedCell) = await cellLeaseService.LockCellsSortedAsync(
                                deviceNo,
                                lockCells,
                                rmsVehicle.current_cell);
                            if (!leaseOk)
                            {
                                if (!string.IsNullOrEmpty(failedCell) && failedCell != rmsVehicle.current_cell)
                                {
                                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****加锁失败1" + failedCell);
                                    await commandBus.Notify(null, "给车加锁失败，货位" + failedCell, "任务号:" + instr.instructions_no.ToString(), cancellationToken: cancellationToken);
                                    return;
                                }
                                if (string.IsNullOrEmpty(failedCell))
                                {
                                    lockedCellOK = false;
                                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****s锁定时候lockedCellOK值false");
                                    return;
                                }
                            }
                            lockedCellOK = true;
                            _logger.LogInformation(1, "DealInstrWithStatus_Send*****lockedCellOK***true****" + lockCells.Length.ToString());
                            _logger.LogInformation(1, "DealInstrWithStatus_Send*****锁定" + willLockCell);
                        }
                        else
                        {
                            // KingKUn 1.0 Step8 回退：原 willLock 顺序加锁
                            for (int i = 0; i < lockCells.Length; i++)
                            {
                                string currentCell = lockCells[i];
                                if (currentCell != null)
                                {
                                    var guidK = await cellCommonRepository.GetGuid(currentCell, Convert.ToInt32(rmsDevice.DeviceNo));
                                    if (string.IsNullOrEmpty(guidK))
                                    {
                                        return;
                                    }
                                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****开始进行加锁调用guid" + i.ToString());
                                    var newGuid = guidS.GenerateGuidWithoutHyphens();
                                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****开始进行加锁" + currentCell);
                                    var re = await cellCommonRepository.LockedRunStatusRmsUpdate(currentCell, guidK, Convert.ToInt32(rmsDevice.DeviceNo), newGuid);
                                    if (!re)
                                    {
                                        if (currentCell != rmsVehicle.current_cell)
                                        {
                                            _logger.LogInformation(1, "DealInstrWithStatus_Send*****加锁失败1" + currentCell);
                                            await commandBus.Notify(null, "给车加锁失败，货位" + currentCell, "任务号:" + instr.instructions_no.ToString(), cancellationToken: cancellationToken);
                                            return;
                                        }
                                    }
                                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****锁定" + currentCell);
                                }
                                else
                                {
                                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****加锁失败2");
                                    await commandBus.Notify(null, "给车加锁失败2，货位" + currentCell, "任务号:" + instr.instructions_no.ToString(), cancellationToken: cancellationToken);
                                    return;
                                }
                                if (i == lockCells.Length - 1)
                                {
                                    lockedCellOK = true;
                                    _logger.LogInformation(1, "DealInstrWithStatus_Send*****lockedCellOK***true****" + lockCells.Length.ToString());
                                }
                            }
                            _logger.LogInformation(1, "DealInstrWithStatus_Send*****锁定" + willLockCell);
                        }

                        // ---------------------------------------------------------------------------
                        // 【旧·KingKUn1.0 Step8 注释保留】willLock 顺序加锁（已迁入上方 if/else）
                        // for (int i = 0; i < lockCells.Length; i++) { ... LockedRunStatusRmsUpdate ... }
                        // ---------------------------------------------------------------------------
                    }
                    else
                    {
                        lockedCellOK = false;
                        _logger.LogInformation(1, "DealInstrWithStatus_Send*****s锁定时候lockedCellOK值false");
                        return;
                    }



                    //if (!lockedCellOK)
                    //{
                    //    lockedCellOK = true;
                    //    _logger.LogInformation(1, "DealInstrWithStatus_Send*****已经正常锁定了" + willLockCell);
                    //}
                    #endregion
                }
                #endregion

                #region  世仓特殊 每次发送任务的时候小任务号必须是新的
                //每次发送的时候取新的任务号
                int intInstructionNoSend = await pLogicAlgorithm.GetRmsInstructionNoAsync();
                //需要把新任务号更新到小任务上
                // await rmsInstructionsRepository.updateRmsSendinstructions_no_send(instr, intInstructionNoSend);

                #region 切点事件 更新发送生成的新的小任务号
                RmsInstructionsScheduleEvent rmsInstructionsEvent = new RmsInstructionsScheduleEvent();
                rmsInstructionsEvent.EventName = "SendNo";
                rmsInstructionsEvent.instr = instr;
                rmsInstructionsEvent.intInstructionNoSend = intInstructionNoSend;
                await commandBus.Trigger(rmsInstructionsEvent, cancellationToken);
                #endregion
                #endregion

                #region  发送消息的报文信息
                //转换成世仓的  111
                sendRCSTaskMessage = new SendRCSTaskMessage()
                {
                    startFlag = 1,                                                                   //开始标志
                    taskNo = Convert.ToInt32(longTaskNo),                                            //大任务号
                    CommandType = intDevice_command_index,                                           //命令类型
                    TaskID = intInstructionNo,                                                       //命令序列号  小任务号 
                    TaskIDSend = intInstructionNoSend,                                               //命令序列号  发给世仓的  每次发新的
                    FromDevice = strStartindexSend,                                                  //起点设备
                    FromBay = Convert.ToInt32(intStartCell_code_rmsSend.Substring(3, 2)),            //起点列号  x-y-z 1-27-06
                    FromRow = Convert.ToInt32(intStartCell_code_rmsSend.Substring(6)),            //起点排号
                    FromTier = Convert.ToInt32(intStartCell_code_rmsSend.Substring(0, 2)),              //起点层号
                    ToDevice = strEndindexSend,                                                      //终点设备
                    ToBay = Convert.ToInt32(intEndCell_Code_rmsSend.Substring(3, 2)),                //终点列号
                    ToRow = Convert.ToInt32(intEndCell_Code_rmsSend.Substring(6)),                //终点排号
                    ToTier = Convert.ToInt32(intEndCell_Code_rmsSend.Substring(0, 2)),                  //终点层号
                    PalletID = strPalletBarcode,                                                      //托盘号
                    Point_Count = intPoint_Count,                                                     //经过的货格数
                    Offset = differences.ToArray(),                                                   //排或者列方向的坐标偏移量数组
                    MaxSpeed = 0,                                                                     //最大车速
                    MaxAcc = 0,                                                                       //最大加速度
                    MaxDcc = 0,                                                                       //最大减速度
                    CTN_Weight = 0,                                                                   //最大减速度  int
                    intRmsNo = intRmsNo,                                                              //当前车号 int
                    strStartCellSend = intStartCell_code_rmsSend,                                     //起点货位 int
                    strEndCellSend = intEndCell_Code_rmsSend,                                         //终点货位 int
                    intStartCell_code_rmsSend = intStartCell_code_rmsSend,                            //起点对应的rms货位
                    strStartindexSend = strStartindexSend,                                            //起点对应的设备号
                    intEndCell_Code_rmsSend = intEndCell_Code_rmsSend,                                //终点对应的rms货位
                    strEndindexSend = intEndCell_Code_rmsSend,                                        //终点对应的rms货位
                    ifNeedReversing = ifNeedReversing,                                                //第一条是不是需要换向
                    intCurDirectionValue = intCurDirectionValue,                                      //当前任务朝向取值   // Up = 1, //Down = 2,    //Left = 3,  //Right = 4
                    intifEdge = intifEdge,                                                            //1是边缘 0不是边缘
                    intDevice_command_index = intDevice_command_index,                                //设备命令
                    startIsMu = startIsMu,                                                            //起点母轨   子轨 1 母轨是2
                    endIsMu = endIsMu,                                                                //终点是母轨   子轨 1 母轨是2
                    intxSeerStar = intxSeerStar,                                                       //X的偏移量 求和的 起点
                    intySeerStar = intySeerStar,                                                       //Y的偏移量 求和的 起点
                    intxSeerEnd = intxSeerEnd,                                                         //X的偏移量 求和的  终点
                    intySeerEnd = intySeerEnd,                                                          //Y的偏移量 求和的 终点
                    intDoorOpen = DoorOpen
                };
                #endregion

                #region 发送之前，还要再查一次锁定货位和车位置
                var lockedCellCount = await cellCommonRepository.SelectnewRouteLockedCount(willLockCell, instr.rms_no);
                var waitOtherRmsCount = await rmsvehiclesRepository.GetwaitOtherRmsNo(willLockCell, instr.rms_no);
                if (lockedCellCount.Count() > 0 || waitOtherRmsCount.Count() > 0)
                {
                    var UpdateRemark = "路径上有其他车辆";
                    if (lockedCellCount.Count() > 0)
                    {
                        UpdateRemark = "路径上有其他车辆，车号：" + lockedCellCount.FirstOrDefault().run_status_rms + "途中有其他车锁定位置" + lockedCellCount.FirstOrDefault().run_status_rms + ",等待该车辆避让或离开。" + "检查的位置：" + lockedCellCount.FirstOrDefault().cell_code;

                        if (lockedCellCount.FirstOrDefault()?.cell_code is { })
                        {
                            string lockedCellDeathStr = lockedCellCount.FirstOrDefault().cell_code;
                            var locedCellDeath = com.GetCellFromZXY(lockedCellDeathStr);
                            var onlyLocedCellDeath = com.GetCellFromZXY(rmsVehicle.current_cell);
                            if (instr.locked_cell.Contains(lockedCellDeathStr) && onlyLocedCellDeath.cell_type == 10 && locedCellDeath.cell_type == 10)
                            {
                                if (Math.Abs(locedCellDeath.f_y - onlyLocedCellDeath.f_y) == 1 || Math.Abs(locedCellDeath.f_x - onlyLocedCellDeath.f_x) == 1)
                                {
                                    UpdateRemark = "路径上有其他车辆，车号：" + lockedCellCount.FirstOrDefault().run_status_rms + "。途中有其他车锁定位置" + lockedCellCount.FirstOrDefault().run_status_rms + ",等待该车辆避让或离开。" + "检查的位置：" + lockedCellCount.FirstOrDefault().cell_code;
                                }
                            }
                        }

                    }
                    else
                    {
                        UpdateRemark = "路径上有其他车辆，车号：" + waitOtherRmsCount.FirstOrDefault().rms_id + "起点或终点有其他车辆" + waitOtherRmsCount.FirstOrDefault().rms_id + ",等待该车辆避让或离开。" + "检查的位置：" + waitOtherRmsCount.FirstOrDefault().current_cell;

                        if (waitOtherRmsCount.FirstOrDefault()?.current_cell is { })
                        {
                            string lockedCellDeathStr = waitOtherRmsCount.FirstOrDefault().current_cell;
                            var locedCellDeath = com.GetCellFromZXY(lockedCellDeathStr);
                            var onlyLocedCellDeath = com.GetCellFromZXY(rmsVehicle.current_cell);
                            if (instr.locked_cell.Contains(lockedCellDeathStr) && onlyLocedCellDeath.cell_type == 10 && locedCellDeath.cell_type == 10)
                            {
                                if (Math.Abs(locedCellDeath.f_y - onlyLocedCellDeath.f_y) == 1 || Math.Abs(locedCellDeath.f_x - onlyLocedCellDeath.f_x) == 1)
                                {
                                    UpdateRemark = "路径上有其他车辆，车号：" + waitOtherRmsCount.FirstOrDefault().rms_id + "。起点或终点有其他车辆" + waitOtherRmsCount.FirstOrDefault().rms_id + ",等待该车辆避让或离开。" + "检查的位置：" + waitOtherRmsCount.FirstOrDefault().current_cell;
                                }
                            }
                        }

                    }



                    //var UpdateRemark = "路径上有其他车辆，车号：" + waitOtherRmsCount?.FirstOrDefault().rms_id + "。起点或终点有其他车辆" + waitOtherRmsCount?.FirstOrDefault().rms_id + ",等待该车辆避让或离开。" + "检查的位置：" + waitOtherRmsCount?.FirstOrDefault().current_cell;
                    if (!string.Equals(instr.remark, UpdateRemark))
                    {
                        //instr.remark = "锁定货位有其他车，或有车在路线上" + waitOtherRmsCount.First().rms_id+;
                        instr.remark = UpdateRemark;
                        await TryUpdateInstructionRemarkAsync(instr); // KingKUn 1.0 Step4
                    }
                    _logger.LogInformation(1, "DealInstrWithStatus_Send****" + "发送时检测存在锁定****" + "rmsLockCell中查到其他情况，不能发送指令" + willLockCell);
                    return;
                }

                if (lockedCellCount.Count() == 0 && waitOtherRmsCount.Count() == 0 && instr.device_command_index < 3 && willLockCell.Length <= 1)
                {
                    return;
                }
                #endregion


                if (lockedCellOK && next is { })
                {
                    await rmsInstructionsRepository.UpdateLastLocked(next, instr.locked_cell);
                }
                #region  利用驱动给PLC 写数据
                //lockedCellOK = false;
                if (lockedCellOK)
                {

                    #region 利用驱动写PLC 数据
                    //充电任务检测当前车位置是不是在充电位置？？？
                    //获取当前设备在base表中当前行的数据
                    // var device = await devieRepository.GetWCSDevice(intRmsNo);
                    //获取出数据库表中配置的驱动类型
                    if (CurDeviceInfo == null || CurDeviceInfo.Parameter == null || instr == null)
                    {
                        _logger.LogInformation(1, "DealInstrWithStatus_Send****发送异常");
                        //throw new ArgumentException("给车加锁失败，货位" + currentCell, "任务号:" + instr.instructions_no.ToString());
                        await commandBus.Notify(null, "发送异常:" + instr.instructions_no.ToString(), cancellationToken: cancellationToken);
                        return;
                    }
                    //反射出实例  
                    var driver = Factory.CreateDriverInstance(CurDeviceInfo.DeviceDriver, serviceProvider);
                    // var a = CurDeviceInfo.Parameter.Value<string>("connection");
                    var exception = await (serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{CurDeviceInfo.Parameter.Value<string>("connection")}")) as IDeviceConnection)
                   .Write(CurDeviceInfo.DeviceIndex.ToString(), await driver.EncodeOutput(intRmsNo, sendRCSTaskMessage))
                   .ContinueWith(t => t.Exception, cancellationToken);
                    if (exception != null)
                    {
                        await commandBus.Notify(nameof(Exception), ErrorEnum.数据写入失败, exception, cancellationToken: cancellationToken);
                        await eventBus.Publish("Device.Unsent", (intRmsNo, ErrorEnum.数据写入失败), cancellationToken);
                        return;
                    }
                    #endregion

                    #region   切点事件  修改发送成功的任务状态 单独的event
                    //执行状态这修改 一个缓存发送状态
                    //延时多长时间发送   延迟2S发送
                    instr.status = 1;
                    if (instr.send_count == 0)
                    {

                        instr.send_count = 1;
                    }
                    else
                    {
                        instr.send_count += 1;
                    }
                    instr.current_cell = startCell.cell_code;
                    instr.remark = "send";
                    instr.send_time = DateTime.Now;
                    if (instr == null)
                    {
                        _logger.LogInformation(1, "DealInstrWithStatus_Send****发送异常instr为空");
                        //throw new ArgumentException("给车加锁失败，货位" + currentCell, "任务号:" + instr.instructions_no.ToString());
                        //await commandBus.Notify(null, "发送异常", cancellationToken: cancellationToken);
                        return;
                    }
                    //更新任务状态    
                    RmsInstructionsScheduleEvent rmsInstructionsScheduleEvent = new RmsInstructionsScheduleEvent();
                    rmsInstructionsScheduleEvent.instr = instr;
                    // rmsInstructionsScheduleEvent.ForwardAndForward = ForwardAndForward;
                    rmsInstructionsScheduleEvent.EventName = "ForwardAndForward";
                    // 切点事件   
                    await commandBus.Trigger(rmsInstructionsScheduleEvent, cancellationToken);

                    #endregion

                    #region  同时操作一行数据异常 注释

                    ////修改语句  怎么写成事件去触发   修改对应的小任务状态   小任务一条一条的
                    //var re = await rmsInstructionsRepository.updateRmsStatusSending(instr);

                    //if (re)
                    //{
                    //}
                    ////直行+直行发送成功 
                    //if (ForwardAndForward)
                    //{
                    //    // 2.当前任务发送成功的时候  给自己状态更新为 - 1   下一条小任务发送时候有执行 + 直行标识  不判断车运动和静止
                    //    await rmsInstructionsRepository.UpdateRmsInstrRemakAndStatus(instr, "ForwardAndForward", -1);
                    //}
                    // 成功事件
                    // await commandBus.Trigger(mapper.Map<AutoSendSuccessEvent>(instr), cancellationToken);
                    #endregion
                }
                #endregion

                _logger.LogInformation(1, "DealInstrWithStatus_Send方法结束****" + instr.instructions_no.ToString());
                LogSendPipelinePhase(instr, SendPipelinePhase.End, "send pipeline finished");
            }
            //catch (SqlException ex1)
            //{
            //    var a = ex1.StackTrace;
            //    foreach (SqlError x in ex1.Errors)
            //    {
            //        if (x.Number==8152)
            //        {
            //            var b = x.Message;
            //            var c = x.LineNumber;

            //        }
            //    }
            //}
            catch (Exception ex)
            {
                var c = ex.StackTrace;
                _logger.LogInformation(1, "DealInstrWithStatus_Send方法异常****" + ex.ToString());
                throw new Exception("DealInstrWithStatus_Send", ex);
            }
           
            finally
            {
                // KingKUn 1.0 Step3：清空本拍快照，避免泄漏到下一次 Send
                _currentSendSnapshot = null;
                //  _lock.Release();
                //安全释放锁
                if (lockAcquired)
                {
                    sem.Release();
                    if (sem.CurrentCount == 1)
                    {
                        _taskSemaphores.TryRemove(instructions_noLocked, out _);

                    }

                }
            }

        }


        /// <summary>
        /// 处理指令为1的数据,如果10秒，没变为2，则重发
        /// </summary>
        /// <param name="instr"></param>
        private async Task DealInstrWithStatus_AlreadSend(Rms_instructions instr, RmsInstructionsScheduleCommand command, CancellationToken cancellationToken)
        {
            try
            {
                var task =  await  rmsInstructionsRepository.InstructionsTaskStatus(instr.instructions_no);

                #region 已发送超过120秒,自动重发

                //先判断发送时间是不是空  是空补充
                if (instr.send_time == null)
                {
                    instr.send_time = DateTime.Now;
                    await rmsInstructionsRepository.updateRmsSendTime(instr);
                    return;
                }

                #region   时间做差计算
                TimeSpan diff = TimeSpan.Zero;
                DateTime currentTime = DateTime.Now;
                //时间计算 做差计算
                if (instr.send_time != null)
                {
                   
                   // var sendTime = DateTime.Parse(instr.send_time);
                    DateTime? sendTime = DateTime.TryParse(instr.send_time?.ToString(), out var time) ? time : null;
                    diff = (TimeSpan)(currentTime - sendTime);

                }
                #endregion



                var sendCount = 5;
                var maxSendCountConfig = com.GetDictValue("四向车指令自动重发次数");
                int.TryParse(maxSendCountConfig, out sendCount);
                if (sendCount <= 0)
                {
                    sendCount = 5;
                }
                if (diff.TotalSeconds > 120 && instr.send_count <= sendCount && instr.device_command_index < 3)
                {

                    if (task != null)
                    {
                       
                        //instr.status = 0;
                        instr.remark = "任务发送了车不执行，进行重发";
                        await rmsInstructionsRepository.UpdateRmsInstrRemakAndStatus(instr, "任务发送了车不执行，进行重发", 6);
                        //await rmsInstructionsRepository.DeleteInstructionTask(instr.task_no);
                        ////string Message = instr.rms_no + "发送指令，没响应，自动重发。指令号：" + instr.instructions_no;
                        ///
                        _logger.LogInformation(1,"当前任务超过2分钟没有直行，自动进行重发");
                    }
                    //else
                    //{
                    //    instr.status = 999;
                    //    instr.remark = "发送指令，没响应。未找到四向车任务，自动删除";
                    //    await rmsInstructionsRepository.UpdateRmsInstrRemakAndStatus(instr, "发送指令，没响应。未找到四向车任务，自动删除");

                    //    string ActionName = "RMS发送";
                    //    string ControllerName = instr.pallet_barcode;
                    //    string Message = instr.rms_no + "发送指令，没响应。未找到四向车任务，自动删除。指令号：" + instr.instructions_no;
                      
                    //}
                }
                #endregion

                #region 指令发送1分钟不动作，报警

                //if (diff.TotalSeconds > 10 && instr.device_command_index < 30)
                //{
                //    if (instr.instructions_level < com.RmsSoftwareAlarm)
                //    {
                //        if (rms.CurrentCell == instr.start_cell)
                //        {
                //            instr.remark = "";
                //            _rmsInstructionsRep.CopyNew().AsUpdateable()
                //                .SetColumns(a => a.InstructionsLevel == RmsEnum.RmsNotMove)
                //                .Where(a => a.InstructionsId == instr.InstructionsId).ExecuteCommand();
                //        }

                //    }
                //}
                #endregion

            }
            catch (Exception ex)
            {
              // StackTrace st = new();
               //string  TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
               //string Message = ex.Message + ex.StackTrace;

            }
            return;
        }

        /// <summary>
        /// 直行加直行
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="command"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        private async Task DealInstrWithStatus_AheadandAhead(Rms_instructions instr, RmsInstructionsScheduleCommand command, CancellationToken cancellationToken)
        {
            try
            {

                //取出当前任务的 send_time 超过3S了就可以发下一段
                var task = await rmsInstructionsRepository.InstructionsAllInfo(instr.instructions_no);

                #region 已发送超过10秒,自动重发

                //先判断发送时间是不是空  是空补充
                if (instr.send_time == null)
                {
                    instr.send_time = DateTime.Now;
                    await rmsInstructionsRepository.updateRmsSendTime(instr);
                    return;
                }

                #region   时间做差计算
                //时间计算 做差计算
                DateTime currentTime = DateTime.Now;
                TimeSpan diff = TimeSpan.Zero;
              //  var sendTime = DateTime.Parse(instr.send_time);
                if (instr.send_time != null)
                {
                    DateTime? sendTime = DateTime.TryParse(instr.send_time?.ToString(), out var time) ? time : null;
                    diff = (TimeSpan)(currentTime - sendTime);
                }
                #endregion


                //if (diff.TotalSeconds > 2)
                //{

                //    if (task != null)
                //    {
                //        instr.status = 0;
                //        instr.remark = "直行加直行第二段已经发送";
                //        await rmsInstructionsRepository.UpdateRmsInstrStatusAndremark(instr, "直行加直行第二段已经发送", 0);

                //       // string Message = instr.rms_no + "发送指令，没响应，自动重发。指令号：" + instr.instructions_no;
                //    }
                  
                //}
                #endregion

            }
            catch (Exception ex)
            {
                // StackTrace st = new();
                //string TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
                //string Message = ex.Message + ex.StackTrace;

            }
            return;
        }


        private readonly SemaphoreSlim _Finish = new SemaphoreSlim(1, 1);


        /// <summary>
        /// 处理指令为999的数据
        /// Kevin
        /// 
        /// 
        /// </summary>
        /// <param name="instr"></param>
        public async Task<bool> DealInstrWithStatus_Finish(Rms_instructions instr, RmsInstructionsScheduleCommand command, CancellationToken cancellationToken)
        {
            #region
            await _Finish.WaitAsync(cancellationToken);
            bool result = false;
            try
            {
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
                                        if (startCell.cell_type == 10 && startCell.double_fork == 1 && instr.CommandType !=1 && !string.IsNullOrEmpty(startCell.cell_code_wms))
                                        {
                                            //母轨不用更改货位状态    站体逻辑有货
                                            var logicStock = await cellCommonRepository.SelectCellByCellWMS(startCell.cell_code_wms);

                                            if (logicStock != null && logicStock.cell_code != null)
                                            {
                                                //await cellCommonRepository.UpdateCellIsDelete(logicStock.cell_code, false);
                                            }
                                        }
                                        else
                                        {
                                            startCell.cell_status = 0;   //起点无货
                                            startCell.run_status = 0;    //取消wcs锁定
                                            //await cellCommonRepository.UpdateCellStatusandRunStatus(startCell.cell_code, "0", "0");

                                            _logger.LogInformation(1,"DealInstrWithStatus_Finish****取货任务完成时,小任务号：" + instr.instructions_no + "货位****" + startCell.cell_code + "****变更为无货");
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
                    #region 送货完成时，把大任务标记为送货完成（同时更新终点货位的状态和锁定状态）   更新终点位置有货的  推给前端
                    //输送线逻辑有货
                    if (instr.device_command_index == 4)
                    {
                        if (task != null && (task.task_kind != 100 && task.task_kind != 99))
                        {

                            var endCell = await cellCommonRepository.GetCellFromZXY(instr.end_cell);


                            if (endCell != null )//&& (!string.IsNullOrEmpty(endCell.cell_code_wms) || endCell.cell_code_wms == "0")
                            {
                                //出库站台加逻辑有货
                                if (endCell.cell_type == 10 &&   endCell.double_fork == 1 && (instr.CommandType ==2|| instr.CommandType ==3)&&!string.IsNullOrEmpty(endCell.cell_code_wms))
                                {
                                    //母轨不用更改货位状态  用来做逻辑有货
                                    await cellCommonRepository.UpdateCellIsDelete(endCell.cell_code, true);
                                }
                                else
                                {
                                    endCell.cell_status = 1; //终点有货
                                    //endCell.run_status = 0;  //取消wcs锁定

                                    //run_status_rms 变成0  cell_status 变成1 有货
                                    //await cellCommonRepository.UpdateCellStatusandRunStatus(endCell.cell_code, "1", "0");
                                    string ControllerName = instr.pallet_barcode;
                                    _logger.LogInformation(1, "DealInstrWithStatus_Finish****放货完成更新货位有货库存,任务号:" + instr.task_no.ToString());

                                }
                            }
                            //大任务标记完成
                            task.status = 999;
                            await irmstaskRepository.updateRmsStatus(task);
                            //   _wcstaskRep.CopyNew().AsUpdateable().SetColumns(a => a.Status == 3).Where(a => a.Status > 0 && a.Status < 3 && a.PalletBarcode == instr.PalletBarcode).ExecuteCommand();
                        }
                    }
                    #endregion

                    #region 指令完成时，将所有的run_status_rms 锁定的货位释放,即lockedcell
                    if (instr.locked_cell != null && instr.locked_cell.Length > 0 && (instr.device_command_index ==1 || instr.device_command_index == 2))
                    {
                        //await cellCommonRepository.UpdateRunStatusRms(instr.rms_no);
                        _logger.LogInformation(1, "大任务完成解锁****车号:" + instr.rms_no.ToString());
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
                //这里不用更新re的值

                //string TraceId = System.Reflection.MethodBase.GetCurrentMethod().DeclaringType.FullName;
                //string Message = ex.Message + ex.StackTrace;
                _logger.LogInformation(1,"四向车小任务完成时候异常"+ex.Message);


            }
            finally
            {
                _Finish.Release();
            }
            return result;
            #endregion
        }


        /// <summary>
        /// Update KUn 2.0 增加多锁定下一段路径得补充逻辑  参数  rmsTasks string nextLockedCell
        //1.锁定下一段时候 做判断 1.1先判断当前任务步骤是 是1 还是3
        //2.是1 判断起点 是不是货位 ，是2 判断终点是不是货位
        //有车 判断 取出锁定的下一段 终点位置
        //对应的X 是不是跟终点（逻辑2的）的X相等，
        //相等判断Y  终点Y大于任务Y，Y+1 新坐标，反之Y-1新坐标
        //利用新坐标判断当前通道有无车，有车多锁定的下一段 去掉终点
        /// </summary>
        /// <param name="rMSTasks"></param>
        /// <param name="nextLockedCell"></param>
        /// <returns></returns>
        public async Task<string> examineEndDestion(RMSTasks rMSTasks, string nextLockedCell)
        {

            string checkCellCode = rMSTasks.status switch
            {
                1 => rMSTasks.Start_cell,
                3 => rMSTasks.End_Cell,
                _ => string.Empty
            };

            if (string.IsNullOrEmpty(checkCellCode))
            {
                return nextLockedCell;
            }

            var checkCellCodeCellTable = com.GetCellFromZXY(checkCellCode);

            //终点是站台的没这个问题
            if (checkCellCodeCellTable.cell_type == 1)
            {
                string lastCellCode = string.Empty;

                #region    取出多锁定点位最后一位
                if (!string.IsNullOrEmpty(nextLockedCell))
                {
                    int lastSemicolonIndex = nextLockedCell.LastIndexOf(';');
                    string temp = lastSemicolonIndex >= 0
                        ? nextLockedCell.Substring(lastSemicolonIndex + 1)
                        : nextLockedCell;

                    lastCellCode = temp.Trim();
                    if (string.IsNullOrWhiteSpace(lastCellCode))
                    {
                        lastCellCode = string.Empty;
                    }
                }
                #endregion
                if (string.IsNullOrWhiteSpace(lastCellCode))
                {
                    return nextLockedCell;
                }
                try
                {
                    //int intLastX = Convert.ToInt32(lastCellCode.Substring(3,2));
                    //int intCheckX = Convert.ToInt32(checkCellCode.Substring(3, 2));
                    int intLastX = (lastCellCode[3] - '0') * 10 + (lastCellCode[4] - '0');
                    int intCheckX = (checkCellCode[3] - '0') * 10 + (checkCellCode[4] - '0');
                    if (intLastX == intCheckX)
                    {
                        int intEndY = 0;
                        int intLastY = (lastCellCode[6] - '0') * 10 + (lastCellCode[7] - '0');
                        int intCheckY = (checkCellCode[6] - '0') * 10 + (checkCellCode[7] - '0');
                        if (intLastY > intCheckY)
                        {
                            intEndY = intLastY - 1;
                        }
                        else
                        {
                            intEndY = intLastY + 1;
                        }
                        string strLastNewCheckCell = checkCellCode.Substring(0, 6) + intEndY.ToString("D2");

                        if (strLastNewCheckCell.Length == 8)
                        {
                            var checkLastCellCodeCell = com.GetCellFromZXY(strLastNewCheckCell);

                            if (checkLastCellCodeCell != null)
                            {
                                var strCheckGroupCell = com.GetAllSameGroupString(checkLastCellCodeCell.group_cell);
                                if (strCheckGroupCell != null)
                                {
                                    string[] cellArray = strCheckGroupCell?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
                                    foreach (var item in cellArray)
                                    {
                                        var ifHaveVehical = await rmsvehiclesRepository.GetCurrentCellRmsVehicle(item);
                                        if (ifHaveVehical?.Any() == false)
                                        {
                                            continue;
                                        }
                                        else
                                        {
                                            int lastSemicolonIdx = nextLockedCell.LastIndexOf(';');
                                            var result = lastSemicolonIdx >= 0 ? nextLockedCell.Substring(0, lastSemicolonIdx) : string.Empty;
                                            return result;
                                        }
                                    }

                                }
                            }
                        }

                    }
                }
                catch (Exception ex)
                {

                   
                }
              
            }

            return nextLockedCell;
        }


    }
}
