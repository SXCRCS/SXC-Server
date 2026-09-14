using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualBasic;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Azure.Core.HttpHeader;
using static System.Net.Mime.MediaTypeNames;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 四向车对应逻辑封装的 具体逻辑的算法
    /// </summary>
    public class PreProcessing
        (
        AStar astart,
        ILogger<PreProcessing> _logger,
        CommonOption commonOption,
        IRMSTaskRepository irmstaskRepository,
        IRmsvehiclesRepository rmsvehiclesRepository,
        ICellCommonRepository cellCommonRepository,
        IRmsInstructionsRepository irmInstructionsRepository,
        IDictDataRepRepository dictDataRepRepository,
        PLogicAlgorithm pLogicAlgorithm,
        BiRang biRang
        )
    {
        //AStar astart;
       // private readonly ILogger<CommonOption> _logger;
        //共给基础类
      //  public CommonOption commonOption;
      //  public AStarAlgorithmMapp aStarAlgorithmMapp;
       // public IRMSTaskRepository irmstaskRepository;
       // public IRmsvehiclesRepository rmsvehiclesRepository;
      //  public ICellCommonRepository cellCommonRepository;
      //  public IRmsInstructionsRepository irmInstructionsRepository;
      //  public IDictDataRepRepository dictDataRepRepository;
       // public PLogicAlgorithm pLogicAlgorithm;
      //  public BiRang biRang;




        /// <summary>
        /// 如果一条指令不能发送，则尝试找到当前可以到达的点，进行拆分
        /// 这是个尝试 不确定任务 具备蠕动功能后是更好  还是 会增加拥堵
        /// 主要思路是在主轨道上进行蠕动    只蠕动一次 当前任务发不下去的时候判断当前任务是不是在主轨道
        /// </summary>
        public async Task< bool> TryPrePorcessingChukuArea(Rms_instructions instr)
        {
            bool result = false;

            if (instr.status != 0)
            {
                return result;
            }
            //如果一条指令无法发送   判断当前点位他能发送到的 并且是5个点以上的（能行走点）
            //现在这个蠕动方式用在主轨道  先进行测试
            //先取出 所有锁定点
            var allLockedPoint = instr.locked_cell;
            //从当前起点开始往下找 至少5个点，找到不满足条件点为止 
            //判断当前点 被锁定没有
            //写一个通用方法  判断点给钱点 是否满足条件
            //当前点没被锁定  当前点没车  当前点不是抢占点 

            #region  正常逻辑
            //下面开始遍历点
            string[] changeNode = allLockedPoint.Split(";");
            int count = 0;
            string strTempNode = "";
            foreach (var item in changeNode)
            {
                var re = await AheadDetedCurrentNode(instr, item);
                if (re)
                {
                    count++;
                    strTempNode = item;
                }
                else
                {
                    if (count < 1)
                    {
                        strTempNode = "";
                        return result;
                    }
                    else
                    {
                        break;
                    }
                }
            }
            #endregion

            #region  dapper不支持
            //找到锁定点了面最远那个满足条件的节点
            //string[] changeNode = allLockedPoint.Split(";");
            //string[] changeNode = allLockedPoint.Split(new[] { ";" }, StringSplitOptions.RemoveEmptyEntries);
            //string strTempNode = "";
            //| 前 5 个节点 | 有效（true） | false | false | false | 验证不通过 → 返回错误 |
            //  前 5 个节点 | 无效（false） | false | true | true | 验证通过 → 但被验证器 1 拦截 |
            //  第 6 个节点 | 有效（true） | true | false | true | 验证通过 → 继续处理 |
            //  第 6 个节点 | 无效（false） | true | true | true | 验证通过 → 终止循环 |
            //var validators = new Func<string, bool>[]
            //{
            //      async node => await AheadDetedCurrentNode(instr, node),
            //      node => Array.IndexOf(changeNode, node) >= 5 || !(await AheadDetedCurrentNode(instr, node))
            //};

            //foreach (var item in changeNode)
            //{
            //    if (!validators.All(validate => validate(item)))
            //        return result;

            //    strTempNode = item;
            //}

            // 1. 将委托数组改为异步类型 Func<string, Task<bool>>
            //var validators = new Func<string, Task<bool>>[]
            //{
            //   // 2. 异步 lambda 需显式处理（保持 async）
            //   async node => await AheadDetedCurrentNode(instr, node),
            //   // 3. 第二个 lambda 内部有 await，必须标记为 async
            //   async node => Array.IndexOf(changeNode, node) >= 5 || !(await AheadDetedCurrentNode(instr, node))
            //};

            //foreach (var item in changeNode)
            //{
            //    // 4. 异步检查：等待所有验证器执行完成并判断是否全部为 true
            //    bool allValid = await Task.WhenAll(validators.Select(v => v(item))).ContinueWith(t => t.Result.All(b => b));

            //    if (!allValid)
            //        return result;

            //    strTempNode = item;
            //}

            #endregion

            int valueX = int.TryParse(commonOption.GetDictValue("不能蠕动区域") ?? "0", out int resultv) ? resultv : 0;

            //if (strTempNode.Substring(3) == "21-19" || Convert.ToInt32(strTempNode.Substring(3,2))>=21 || strTempNode == "")
            if (Convert.ToInt32(strTempNode.Substring(3,2))< valueX || strTempNode == "")
            {
                return false;
            }
            var isOk =await SplitInstructionCheckIsOk(instr, strTempNode);
            if (isOk.Item1 == true)
            {
                return await SplitInstructionAndUpdateOrigin(instr, strTempNode, isOk.Item2);
            }
            return result;
        }
        /// <summary>
        /// 如果一条指令不能发送，且是母轨行走，且锁定的位置有可以PreProcessing的点
        /// 想法是 连续出库区域设置预先 行走点  
        /// 横向主轨可以蠕动  取出满足条件的预先设置的点  用预先设置的点去把大任务拆分
        /// kevin
        /// </summary>
        public  async Task<bool> TryPrePorcessingMugui(Rms_instructions instr)
        {
            bool result = false;

            //能进行蠕动的任务必须是没有发送的
            if (instr.status != 0)
            {
                return result;
            }
            //起点货位信息
            var startCell = commonOption.GetCellFromZXY(instr.start_cell);
            //终点货位信息
            var endCell = commonOption.GetCellFromZXY(instr.end_cell);

            #region 在两条母轨上  初始想法  这种逻辑只在母轨上先做第一版
            if (startCell.f_y != endCell.f_y)
            {
                return result;
            }
            #endregion
            #region 注释
            //string strAvoidGate = string.Empty;
            //string strAvoidNode = string.Empty;
            //if (Convert.ToInt32(instr.start_cell.Substring(0,2))==1)
            //{
            //     strAvoidGate = "一层自由避让点主通道点";
            //    strAvoidNode = "一层自由避让点";
            //}
            //else if (Convert.ToInt32(instr.start_cell.Substring(0, 2)) == 2)
            //{
            //     strAvoidGate = "二层自由避让点主通道点";
            //    strAvoidNode = "二层自由避让点";
            //}
            //else if (Convert.ToInt32(instr.start_cell.Substring(0, 2)) == 3)
            //{
            //    strAvoidGate = "三层自由避让点主通道点";
            //    strAvoidNode = "三层自由避让点";
            //}
            //else if (Convert.ToInt32(instr.start_cell.Substring(0, 2)) == 4)
            //{
            //    strAvoidGate = "四层自由避让点主通道点";
            //    strAvoidNode = "四层自由避让点";
            //}
            #endregion
            int floor = Convert.ToInt32(instr.start_cell.Substring(0, 2));

            (string strAvoidGate, string strAvoidNode) = floor switch
            {
                1 => ("一层自由避让点主通道点", "一层自由避让点"),
                2 => ("二层自由避让点主通道点", "二层自由避让点"),
                3 => ("三层自由避让点主通道点", "三层自由避让点"),
                4 => ("四层自由避让点主通道点", "四层自由避让点"),
                _ => (string.Empty, string.Empty)  // 默认情况
            };

            var oneLayerCommonBrCellRoad = commonOption.GetDictValue(strAvoidGate);
            var nearBrCell = commonOption.GetDictValue(strAvoidNode);
            if (string.IsNullOrEmpty(oneLayerCommonBrCellRoad) == false && string.IsNullOrEmpty(nearBrCell) == false)
            {
                var cellNodes = oneLayerCommonBrCellRoad.Split(';');
                //车堵死避让的点 WMS不存货  禁用的
                var nearBrCellNodes = nearBrCell.Split(';');
                string[] canPreGotoNodes = cellNodes;
                if (canPreGotoNodes == null || canPreGotoNodes.Length == 0)
                {
                    return result;
                }
                foreach (var preNode in canPreGotoNodes)
                {
                    var isOk =await SplitInstructionCheckIsOk(instr, preNode);
                    if (isOk.Item1 == false)
                    {
                        continue;
                    }
                    #region  注释
                    //这逻辑干掉
                    //一层自由避让点主通道点，附近的，一层自由避让点，没有车
                    ////这个是每个蠕动点预留了个特殊避让点  如果车堵死了 带货去这解救自己
                    //int kpLocat = Array.IndexOf(cellNodes, preNode);
                    //var nearKpBrNode = nearBrCellNodes[kpLocat];

                    //isOk =await CheckOneLayerCommonBRCellIsIdle(nearKpBrNode, preNode);
                    //if (isOk == false)
                    //{
                    //    continue;
                    //}
                    #endregion
                    //将一条移动指令拆分成2条移动指令
                    return await SplitInstructionAndUpdateOrigin(instr, preNode, isOk.Item2);
                }
            }
            return result;
        }


        /// <summary>
        /// 一层自由避让点空闲，避让点货位组，和避让点旁边的主轨，都没有车，且没有任务（起点和终点）
        /// </summary>
        public async Task <bool> CheckOneLayerCommonBRCellIsIdle(string brCellCode, string brCellNearRoadCode)
        {
            bool result = false;
            var allRms =await rmsvehiclesRepository.GetRMSVehicleList();
            var brCell = commonOption.GetCellFromZXY(brCellCode);
            var brCellNearRoad = commonOption.GetCellFromZXY(brCellNearRoadCode);


            //避让货位和临近的主轨，不能有车
            var haveRms = allRms.Where(a => a.current_cell == brCellCode || a.current_cell == brCellNearRoadCode);
            if (haveRms.Any())
            {
                return result;
            }

            //整个货位组不能有车和任务
            var groupHaveRmsOrTask =await biRang.TargetHaveRmsOrHaveTask(brCell);
            if (groupHaveRmsOrTask == true)
            {
                return result;
            }
            //避让货位旁的主轨不能有任务起点或终点
            var brRoadHaveRmsOrTask =await biRang.TargetHaveRmsOrHaveTask(brCellNearRoad);
            if (brRoadHaveRmsOrTask == true)
            {
                return result;
            }

            ////车的起点不能是x坐标相同的点,即不能是避让点对应的通道里的
            //var kpCell = RmsInit.GetCellFromZXY(preNode);
            //if (kpCell.FX == startCell.FX)
            //{
            //    break;
            //}

            return true;
        }

        /// <summary>
        /// 判断当前预选的点  
        /// 拆分任务方法 用来判断门  
        /// </summary>
        /// <param name="instr"> 当前任务 </param>
        /// <param name="preNode"> 与行走点</param>
        /// <returns></returns>
        public async Task<(bool, string)> SplitInstructionCheckIsOk(Rms_instructions instr, string preNode)
        {
            bool result = false;
            string newLockedCell = string.Empty;

            if (instr.status != 0)
            {
                return (result, newLockedCell);
            }

            //原来任务将要锁定的货位
            var willLockCell = instr.locked_cell;
            //起点货位从内存中取值
            var startCell = commonOption.GetCellFromZXY(instr.start_cell);
            //终点货位从内存中取值
            var endCell = commonOption.GetCellFromZXY(instr.end_cell);
            // 取出车表
            var allRms = await rmsvehiclesRepository.GetRMSVehicleList();
            //预行走点有其他车
            //var haveRms = allRms.Where(a => a.current_cell == preNode).FirstOrDefault();
            //判断x 和 Y + - 2 都没车
            //List<string> points = new List<string>();
            List<string> points = new List<string> { preNode };

            string[] parts = preNode.Split('-');
            if (parts.Length == 3
                && int.TryParse(parts[1], out int x)
                && int.TryParse(parts[2], out int y))
            {
                // 添加计算后的4个点
                points.Add($"{parts[0]}-{x + 2:D2}-{y + 2:D2}");
                points.Add($"{parts[0]}-{x + 2:D2}-{y - 2:D2}");
                points.Add($"{parts[0]}-{x - 2:D2}-{y + 2:D2}");
                points.Add($"{parts[0]}-{x - 2:D2}-{y - 2:D2}");
            }
            var haveRms = allRms.Where(a => points.Contains(a.current_cell)).FirstOrDefault();




            //预处理的点有其他车
            if (haveRms != null)
            {
                return (result, newLockedCell);
            }

            //1.原指令不包括预行走点      预行走点要在原指令的道路上  
            int kpInWillLockCellStart = willLockCell.IndexOf(preNode);
            if (kpInWillLockCellStart == -1)
            {
                return (result, newLockedCell);
            }

            //2.原指令锁定货位比新指令锁定货位少   拆分成2段任务 第一段是  到预选点   第二段是预选点到终点
            int newSubStringLength = kpInWillLockCellStart + preNode.Length; //不用多锁一个位置
            if (newSubStringLength >= willLockCell.Length)
            {
                return (result, newLockedCell);
            }

            //新指令锁定货位有其他四向车
            var newInstrLockedCell = willLockCell.Substring(0, newSubStringLength);
            //没有车在 新锁定的货位里  
            var newRouteHaveOtherRms = allRms.AsQueryable().Where(a => newInstrLockedCell.Contains(a.current_cell) && a.rms_name != instr.rms_no.ToString()).ToList();
            if (newRouteHaveOtherRms.Count() > 0)
            {
                return (result, newLockedCell);
            }

            //新指令锁定货位有其他四向车锁定货位
            var newRouteLockedCount = await cellCommonRepository.SelectnewRouteLockedCount(newInstrLockedCell, instr.rms_no);
            if (newRouteLockedCount.Count() > 0)
            {
                return (result, newLockedCell);
            }

            //预选点  不是 当前任务的起点
            if (preNode != instr.start_cell)
            {
                var newEndCell = commonOption.GetCellFromZXY(preNode);
                if (newEndCell != null)
                {
                    if (newEndCell.f_x == startCell.f_x || newEndCell.f_y == startCell.f_y)
                    {
                        newLockedCell = newInstrLockedCell;
                        result = true;
                        return (result, newLockedCell);
                    }
                }
            }
            return (result, newLockedCell);
        }

        /// <summary>
        /// 将一条移动指令拆分成两条移动指令，
        /// 大概思路  一个是插入个原来起点到当前预选点的任务
        /// 另一个是拿原来任务修改起点 起点是预选点  变更成第二段任务Kevin
        /// </summary>
        public async Task<bool> SplitInstructionAndUpdateOrigin(Rms_instructions instr, string preMoveLocat, string newInstrLockedCell)
        {
            //新锁定的货位不包含预选点 不行
            if (newInstrLockedCell.Contains(preMoveLocat) == false)
            {
                return false;
            }
            if (newInstrLockedCell.Contains(instr.start_cell) == false)
            {
                return false;
            }
            //查出当前小任务号对应的任务
            var queryInstrAgain = await irmInstructionsRepository.SelectByinstructions_no(instr.instructions_no);
            if (queryInstrAgain != null /*&& queryInstrAgain.RunFast == null && queryInstrAgain.RunFast != 1*/)
            {

                //小任务号
                int instrNo = await pLogicAlgorithm.GetRmsInstructionNoMini();
                Rms_instructions bean = new();
                bean.instructions_no = instrNo;
                bean.task_no = instr.task_no;
                bean.instructions_level = instr.instructions_level;
                bean.status = 0;
                bean.task_kind = instr.task_kind;
                bean.rms_no = instr.rms_no;
                bean.device_command_index = 1;
                bean.locked_cell = newInstrLockedCell;
                bean.start_cell = instr.start_cell;
                bean.end_cell = preMoveLocat;
                bean.current_cell = "-";
                bean.pallet_barcode = instr.pallet_barcode;
                bean.run_fast = 1;

                //两种插入  这个多个run_fast
                var result = await irmInstructionsRepository.InsertInstructionsTaskRD(bean);
                if (result)
                {
                    return false;
                }

                //更新原来指令的起点和，锁定货位
                var originLockedCell = instr.locked_cell;
                int pmlInOriginLockedCellLocatStart = originLockedCell.IndexOf(preMoveLocat);
                if (pmlInOriginLockedCellLocatStart == -1)
                {
                    //原来要锁定的货位里不包含预移动的点，则不能生成预移动指令
                    return false;
                }

                instr.start_cell = preMoveLocat;
                instr.locked_cell = instr.locked_cell.Substring(pmlInOriginLockedCellLocatStart);
                if (instr.run_fast == null)
                {
                    instr.run_fast = 1;
                }
                else
                {
                    instr.run_fast += 1;
                }

                //instr.RunFast = 1;

                //更新  起点  锁定点   remark 
                if (instr != null)
                {
                    instr.remark = "-";
                    await irmInstructionsRepository.UpdateInstructionStartCellandLockCellandRemark(instr);
                    string ControllerName = instr.pallet_barcode;
                    string ActionName = "MoveLittle";
                    string Message = "可以提前执行一段路径。原指令号：" + instr.instructions_no + "新指令号：" + instrNo + ",起点" + instr.start_cell + "终点" + preMoveLocat + "。原锁定：" + originLockedCell + "。新锁定：" + newInstrLockedCell;
                    _logger.LogInformation(1, "SplitInstructionAndUpdateOrigin****条码：" + ControllerName + "蠕动****" + ActionName + "具体信息****" + Message);
                    return true;
                }
                else
                {
                    return false;
                }

            }

            return false;
        }


        /// <summary>
        /// 安全门 Update for KUn 3.0.插入原来起点到预选点的任务  第一段
        /// 1
        /// 2.修改原起点为预选点  第二段
        /// 3.预约锁全程（第二段全程是怕连续车过来 发生碰撞）
        /// 4.预留 预约锁 从预选点开始到结束
        /// </summary>
        /// <param name="instr">小任务</param>
        /// <param name="preMoveLocat">预选点</param>
        /// <param name="newInstrLockedCell">全程锁</param>
        /// <returns></returns>
        public async Task<bool> SplitInstructionOriginSafetyDoor(Rms_instructions instr, string preMoveLocat, string newInstrLockedCell ,string nextLocked)
        {
            if (newInstrLockedCell.Contains(preMoveLocat) == false)
            {
                return false;
            }
            if (nextLocked is not { })
            {
                nextLocked = "-";
            }
            //查出当前小任务号对应的小任务
            var queryInstrAgain = await irmInstructionsRepository.SelectByinstructions_no(instr.instructions_no);
            if (queryInstrAgain != null )
            {
                int instrNo = await pLogicAlgorithm.GetRmsInstructionSafeMini();
                Rms_instructions bean = new();
                bean.instructions_no = instrNo;
                bean.task_no = instr.task_no;
                bean.instructions_level = instr.instructions_level;
                bean.status = 0;
                bean.task_kind = instr.task_kind;
                bean.rms_no = instr.rms_no;
                bean.device_command_index = 1;
                bean.locked_cell = instr.locked_cell;
                bean.start_cell = instr.start_cell;
                bean.end_cell = preMoveLocat;
                bean.current_cell = "-";
                bean.pallet_barcode = instr.pallet_barcode;
                bean.run_fast = 0;
                bean.CommandType = instr.CommandType;
                bean.ifPassDoor = "on";
                bean.DoorClosingSign = nextLocked;
                var result = await irmInstructionsRepository.InsertInstructionsTaskDoor(bean);
                if (!result)
                {
                    return false;
                }

                //更新原来指令的起点和，锁定货位
                var originLockedCell = instr.locked_cell;
                int pmlInOriginLockedCellLocatStart = originLockedCell.IndexOf(preMoveLocat);
                if (pmlInOriginLockedCellLocatStart == -1)
                {
                    return false;
                }

                instr.start_cell = preMoveLocat;
                instr.locked_cell = instr.locked_cell.Substring(pmlInOriginLockedCellLocatStart);
                if (instr.run_fast == null)
                {
                    instr.run_fast =0;
                }
                else
                {
                    instr.run_fast = 0;
                }

                //instr.RunFast = 1;

                //更新  起点  锁定点   remark 
                if (instr != null)
                {
                    instr.remark = "-";
                    instr.ifPassDoor = "on";
                    string newLocked = instr.locked_cell[(instr.locked_cell.IndexOf(';') + 1)..];
                    instr.DoorClosingSign = nextLocked;
                    await irmInstructionsRepository.UpdateInstructionDStartCellandLockCellandRemark(instr);




                    #region 注释
                    //string ControllerName = instr.pallet_barcode;
                    //string ActionName = "MoveLittle";
                    //string Message = "可以提前执行一段路径。原指令号：" + instr.instructions_no + "新指令号：" + instrNo + ",起点" + instr.start_cell + "终点" + preMoveLocat + "。原锁定：" + originLockedCell + "。新锁定：" + newInstrLockedCell;
                    //_logger.LogInformation(1, "SplitInstructionAndUpdateOrigin****条码：" + ControllerName + "蠕动****" + ActionName + "具体信息****" + Message);
                    #endregion

                    string palletBarcode = instr.pallet_barcode;
                    string msg = $"过安全门的预选点拆分路径。原指令号：{instr.instructions_no} 新指令号：{instrNo}，起点：{instr.start_cell} 终点：{preMoveLocat}。原锁定：{originLockedCell}。新锁定：{newInstrLockedCell}";
                    _logger.LogInformation(1, "SplitInstructionAndUpdateUpdate****条码：{PalletBarcode} 蠕动****MoveLittle****{Message}", palletBarcode, msg);
                    return true;
                }
                else
                {
                    return false;
                }
            }

            return false;
        }

        /// <summary>
        /// 检测当前点位  被没被锁定   当前点位有没有车   当前点没被锁定  当前点不是抢占点 
        /// 这个只适用轨道 点位使用 
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="preNode"></param>
        /// <returns></returns>
        public async Task<bool> AheadDetedCurrentNode(Rms_instructions instr, string preNode)
        {
            bool result = false;
            //车任务运行了就不蠕动了
            if (instr.status != 0)
            {
                return result;
            }
            if (string.IsNullOrEmpty(preNode) || preNode.Length < 2)
            {
                return result; 
            }
            int.TryParse(preNode.AsSpan(0, 2), out int intZ);
            //string strIntersection = $"{intZ:D2}-03-19";
            //取出当前点 判断当前点货位状态信息  要取时时的不能用内存
            var currentCell =await cellCommonRepository.GetCellFromZXY(preNode);
            //判断当前点被没被锁定  先判断当前是轨道   

            //return currentCell is null ||currentCell.cell_code != strIntersection || currentCell.cell_type != 10 || currentCell.run_status_rms != 0
            //       ? result:await AheadDetedCurrentNodeHaveCar(instr, preNode);


            // 4. 条件判断（利用||的短路特性，避免null引用）
            if (currentCell is null
                //|| currentCell.cell_code != strIntersection
                || currentCell.cell_type != 10
                || currentCell.run_status_rms != 0)
            {
                return result; // 确保result已在方法中定义并初始化
            }
            else
            {
                return await AheadDetedCurrentNodeHaveCar(instr, preNode);
            }


        }
        /// <summary>
        /// 判断当前位置有没有车  通用方法  判断当前位置有没有车
        /// </summary>
        /// <param name="instr"></param>
        /// <param name="preNode"></param>
        /// <returns></returns>

        public async Task< bool> AheadDetedCurrentNodeHaveCar(Rms_instructions instr, string preNode)
        {
            bool result = false;
            //判断当前位置有没有车
            var currentCar =await rmsvehiclesRepository.GetCurrentCellRmsVehicle(preNode);
            //return currentCar is null || currentCar.Count()!=0|| currentCar.Any(a=> a.current_cell == preNode)? result:true ;


            if (currentCar == null)
                return false; 

            // 判断是否有车在当前位置
            bool hasCarInCurrentCell = currentCar.Any(a => a.current_cell == preNode);

            return hasCarInCurrentCell;


        }




    }
}
