using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Mysqlx.Session;
using MySqlX.XDevAPI.Common;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Google.Protobuf.Reflection.SourceCodeInfo.Types;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 这个公共基础方法是个单例 
    /// </summary>
    /// <param name="serviceProvider"></param>
    public class CommonOption
        (
      // IServiceProvider serviceProvider,
        ILogger<CommonOption> _logger

        )
    {

        /// <summary>
        /// 调度已经获取任务，默认值7
        /// </summary>
        public readonly int TASKCONTROLREADED = 7;

        public  int RmsTaskSplitError = 201;    //四向车任务拆分异常   拆分不了的任务  提示出来  人工干预 Update KUn 2.0
        public  int RmsTaskCancleVehical = 206;    //取消车
        public  int RmsTaskCanalNeedPutGood = 204;    //四向车 送货执行不下去了  需要取消当前车任务  把库存更新回去
        public int RouteHaveGood = 910;   //途中有货
        //充电位
        //public  string oneLayer_FirstBatteyLocat = "01-02-18";
        //public  string twoLayer_FirstBatteyLocat = "02-02-18";
        //public  string threeLayer_FirstBatteyLocat = "03-02-18";
        //public  string fourLayer_FirstBatteyLocat = "04-02-18";
        public  int RmsSoftwareAlarm = 900;    //软件报警状态：900到999
        public  int RmsNotMove = 998;  //未移动
        public  int RmsDeathLock = 994; //新的死锁
        /// <summary>
        /// 特殊坐标点  左上角集中出库点 
        /// Update KUn 2.0
        /// </summary>
        //public string OneLayerHuikuCellCode = "01-23-20";

        // public  List<DictDataRep> _dictDataRep;
        public IEnumerable<DictDataRep> _dictDataRep;

        //出库任务终点站台 
        //public string ChukuCellCodeTotal = "01-01-20;02-01-20;03-01-20;04-01-20";




        //public IDictDataRepRepository dictDataRepRepository = serviceProvider.GetService<IDictDataRepRepository>();
        // public IRMSTaskRepository irmstaskRepository = serviceProvider.GetService<IRMSTaskRepository>();
        //  public IRmsvehiclesRepository rmsvehiclesRepository = serviceProvider.GetService<IRmsvehiclesRepository>();
        //  public ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
        // public IRmsInstructionsRepository rmsInstructionsRepository = serviceProvider.GetService<IRmsInstructionsRepository>();
        //   public IWCSTaskRepository wCSTaskRepository = serviceProvider.GetService<IWCSTaskRepository>();


        //拼音上阵 怎么low怎么来
        public string TopPriority = string.Empty;
        public string rukuConveyorCellCode = string.Empty;
        public string huikuConveyorCellCode = string.Empty;
        public string chukuConveyorCellCode = string.Empty;
        public string rukuAreaCellCode1 = string.Empty;
        public string rukuAreaCellCode2 = string.Empty;
        public string rukuAreaCellCode3 = string.Empty;
        public string rukuAreaCellCode4 = string.Empty;
        public string chaoshiConfig = string.Empty;


        //把货位放到内存里  放到容器里 就不用静态方法
        public  List<WCSCELL> allCell = new List<WCSCELL>();
        
        //public Dictionary<string, WCSCELL> allCellDict = new Dictionary<string, WCSCELL>();
        //public ConcurrentDictionary<string, WCSCELL> allCellDict = new ConcurrentDictionary<string, WCSCELL>();
        ///// <summary>
        ///// 加载到内存中的设备信息集合
        ///// </summary>
        //public static Dictionary<int, WCSDEVICE> DeviceInfo
        //{
        //    get { return _DeviceInfo; }
        //    set { _DeviceInfo = value; }
        //}
        //初始化加载WCS_Device表里的所有数据
        //public CommonOption(ILogger<CommonOption> logger)
        //{
        //    _logger = logger;
        //}



        /// <summary>
        /// 通过货位号查询出当前货位的基础属性表
        /// Update KUn 2.0
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        public WCSCELL GetCellFromZXY(string cellCode)
        {
            //allCellDict.TryGetValue(cellCode, out var targetCell);
            //return targetCell;
            //var cell = allCell.Where(a => a.cell_code == cellCode).FirstOrDefault();
            //return allCell.Where(a => a.cell_code == cellCode).FirstOrDefault();
            //return allCell?.FirstOrDefault(a => a.cell_code == cellCode); ;

            return allCell.Where(a => a.cell_code == cellCode).FirstOrDefault();
        }
        /// <summary>
        /// Update KUn 3.0
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        public WCSCELL GetCellFromCellWms(string cellCode)
        {

            return allCell.Where(a => a.cell_code_wms == cellCode).FirstOrDefault();
        }
        /// <summary>
        /// 通过CellCodeRms 字段找出当前系统配置的真实的排列层
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        public WCSCELL GetCellFromRmsCellCode(string cellCode)
        {
           // var cell = allCell.Where(a => a.cell_code_rms == cellCode).FirstOrDefault();
            return allCell.Where(a => a.cell_code_rms == cellCode).FirstOrDefault();
        }






        /// <summary>
        /// 用内存取出所有的同组货位    入参是同组货位
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        public List<WCSCELL> GetAllSameGroup(string cellCode)
        {
            // 取出当前货位组对应的货位  除了自己  是货位
            var sameGroup = allCell.Where(a => a.group_cell == cellCode && a.cell_type == 1);
            if (sameGroup.Any())
            {
                List<WCSCELL> sameGroupCellStart = new(); 
                foreach (var sameGroupCell in sameGroup)
                {
                    sameGroupCellStart.Add(sameGroupCell);
                }
                return sameGroupCellStart;
            }
            else
            {
                return null;
            }
        }
        /// <summary>
        /// 取出当前货位组的所有货位
        /// Update KUn 2.0
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        public string GetAllSameGroupString(string cellCode)
        {
            // 取出当前货位组对应的货位  是货位
            var sameGroup = allCell.Where(a => a.group_cell == cellCode && a.cell_type == 1);
            if (sameGroup?.Any()==true )
            {
                StringBuilder sameGroupCellStart = new();
                foreach (var sameGroupCell in sameGroup)
                {
                    sameGroupCellStart.Append(sameGroupCell.cell_code).Append(";") ;
                }
                return sameGroupCellStart.ToString();
            }
            else
            {
                return null;
            }
        }
        /// <summary>
        /// 取出排除自己的同组货位
        /// Update KUn 2.0
        /// </summary>
        /// <param name="cellCode"></param>
        /// <returns></returns>
        public List<WCSCELL> GetAllSameGroupExceptSelf(string group_cell, string cellCode)
        {
            if (group_cell == null)
            {
                return null;
            }
            // 取出当前货位组对应的货位  除了自己  是货位
            var sameGroup = allCell.Where(a => a.group_cell == group_cell && a.cell_type == 1 && a.cell_code != cellCode);
            if (sameGroup.Any())
            {
                //List<WCSCELL> sameGroupCellStart = new();
                //foreach (var sameGroupCell in sameGroup)
                //{
                //    sameGroupCellStart.Add(sameGroupCell);
                //}
                //return sameGroupCellStart;
                //return sameGroup.ToList();
                return new List<WCSCELL>(sameGroup);
            }
            else
            {
                return null;
            }
        }

        /// <summary>
        /// 从数据库字典中读取配置 
        /// </summary>
        /// <param name="code"></param>
        /// <returns></returns>
        public string GetDictValue(string code)
        {
            try
            {
                if (_dictDataRep == null)
                {
                    System.Threading.Thread.Sleep(3000);
                    //if (_dictDataRep == null)
                    //{
                    //    System.Threading.Thread.Sleep(3000);
                    //}
                }
                //复制新的集合查询   实现CopyNew
                var TempdictDataRep = _dictDataRep;

                //AsQueryable  延迟查询减少数据 传输 和处理的开销 .AsQueryable()
                var temp = TempdictDataRep.Where(a => a.code == code).FirstOrDefault();
                if (temp != null)
                {
                    if (!string.IsNullOrEmpty(temp.value))
                    {
                        return temp.value;
                    }
                }
                else
                {
                    _logger.LogInformation("从字典中读取配置错误,Code：" + code + ",Value值的为空，给程序返回空字符串");
                }
            }
            catch (Exception ex)
            {

                _logger.LogInformation("从字典中读取配置错误,Code：" + code + ",Value值的为空，给程序返回空字符串", ex.Message);
            }

            return string.Empty;
        }

        /// <summary>
        /// 四向车是否自动可用，检测连接状态，自动状态，  Kevin
        /// 1.车PLC 连接状态 数据库中的字段
        /// 2.车手动还是自动
        /// 3.车允许不允许接收任务
        /// </summary>
        /// <param name="rmsNo"></param>
        public async Task<bool> CheckRmsAutoUseful(string rmsNo, IServiceProvider serviceProvider)
        {
            IRmsvehiclesRepository rmsvehiclesRepository = serviceProvider.GetService<IRmsvehiclesRepository>();
            bool result = true;
            StringBuilder sb = new StringBuilder();

            #region  注释
            //var tempRms = await rmsvehiclesRepository.GetRMS();
            //var rms = tempRms.AsQueryable().Where(a => a.rms_name == rmsNo).ToList();
            #endregion

            var rms = await rmsvehiclesRepository.GetRmsVehicle(Convert.ToInt32(rmsNo));

            #region   老咕噜棒子
            //if (rms != null)
            //{
            //    if (rms.auto != 1 || string.IsNullOrEmpty(rms.auto.ToString()))
            //    {
            //        sb.Append("****数据库配置为禁止自动控制；" + rms.rms_id);
            //        result = false;
            //    }

            //    if (rms.connected != 1 || string.IsNullOrEmpty(rms.connected.ToString()))
            //    {
            //        sb.Append("****数据库中车辆未连接；" + rms.rms_id);
            //        result = false;
            //    }

            //    if (rms.hand_status != 1 || string.IsNullOrEmpty(rms.hand_status.ToString()) || rms.hand_status.ToString() == "")
            //    {
            //        sb.Append("****数据库中车辆未处于自动状态；" + rms.rms_id);
            //        result = false;
            //    }
            //}
            //else
            //{
            //    sb.Append("找不到四向车").Append(rmsNo);
            //    result = false;
            //}
            #endregion

            if (rms == null)
            {
                sb.Append("找不到四向车").Append(rmsNo);
                result = false;
            }
            else
            {
                // 定义状态与提示信息的映射集合
                //1.auto  是否自动分配任务
                //2.当前车是否在线  0-未连接   1-连接
                //3.hand_status  1-自动  2-手动
                var statusCheckItems = new List<(int Status, string Tip)>
                                      {
                                          (rms.auto, "****当前车设置禁止自动控制；"),
                                          (rms.connected, "****当前车辆未连接；"),
                                          (rms.hand_status, "****车辆未处于自动状态；")
                                      };

                foreach (var item in statusCheckItems)
                {
                    string statusStr = item.Status.ToString();
                    if (item.Status != 1 || string.IsNullOrWhiteSpace(statusStr))
                    {
                        sb.Append(item.Tip).Append(rms.rms_id);
                        result = false;
                    }
                }
            }

            string errMessage = string.IsNullOrWhiteSpace(sb.ToString()) ? $"{rms.rms_id}车状态可用!" : sb.ToString();
            _logger.LogInformation(1, $"CheckRmsAutoUseful****车状态:{errMessage}");

            #region   log
            //string errMessage = sb.ToString();
            //if (string.IsNullOrEmpty(errMessage)) { errMessage = $"{ rms.rms_id}车状态可用!"; }


            #endregion

            return result;
        }



        public async Task<bool> CheckVehicelSafetyArea(int intZ,int value, params string[] strLocation)
        {
            int faultCode1 = value;
            int[] bits1 = new int[8];
            for (int i = 0; i < 8; i++)
            {
                int mask = 1 << i;
                bits1[i] = (faultCode1 & mask) != 0 ? 1 : 0;
                if (bits1[i] == 1)
                {
                    string configArea = $"{intZ}层安全区";
                    string area = $"Area{i+1}";
                    var areaObj = GetDictValue(configArea);
                    JObject data = JObject.Parse(areaObj);
                    var areaValue = data[area] as JArray;

                    List<int> fourAre = new List<int>();
                    foreach (var item in areaValue)
                    {
                        fourAre.Add((int)item);
                    }
                    var x1 = fourAre[0];
                    var x2 = fourAre[1];
                    var y1 = fourAre[2];
                    var y2 = fourAre[3];
                    foreach (var strLTempValue in strLocation)
                    {
                        var tX = Convert.ToInt32(strLTempValue[3..5]);
                        var tY = Convert.ToInt32(strLTempValue[6..]);
                        if (tX>=x1&& tX<=x2 && tY>= y1&&tY <=y2)
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }







        /// <summary>
        /// 0-电量低，1-可用，2-充电中可用
        ///  电量写死的 低于20的不分任务
        /// </summary>
        /// <param name="rms"></param>
        /// <param name="errMessage"></param>
        /// <returns></returns>
        public int CheckBatteyUsefulStatus(Rms_vehicles rms, out string errMessage)
        {

            int resule = 1;
            StringBuilder sb = new StringBuilder();
            var lowBatteyLimit = GetDictValue("完全不分配任务的电量");
            int lowBatteyLimitSetting = int.TryParse(lowBatteyLimit, out int result) ? result : 40;


            //0是未充电  1是充电中
            if (rms.batteing == 1)
            {
                sb.Append("数据库中车辆充电中；");
                resule = 2;
                //如果充电中，要比不分配任务的电量高5，才可以 Battey 电量百分比
                //理论充电中的车也可以干活，但是如果充电中的车的电量比50电量还底就不能去干活
                if (rms.battey < lowBatteyLimitSetting + 10)
                {
                    sb.Append("车辆充电中，且电量未充10%,不能工作");
                    resule = 0;
                }
            }


            //电量底的也不能执行
            if (rms.battey < lowBatteyLimitSetting)
            {
                sb.Append("数据库中车辆电量低；");
                resule = 0;
            }

            errMessage = sb.ToString();
            return resule;
        }



        /// <summary>
        /// 将入出库数量初始化限制好
        /// 1.入库物流线  举例01-05-09; 四向车任务的起点是入库物流线，则先分车，但限制车的数量
        /// 2.回库物流线 四向车任务的起点是回库物流线，优先级比出库的高，不限制车辆
        /// 3.出库物流线 四向车任务的终点是出库物流线，限制车的数量，要考虑物流线上的货物
        /// </summary>
        public async Task InitConnectRmsServer(IServiceProvider serviceProvider)
        {
            ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            //不能用这个异步  这个异步存在滞后问题
            //  Task.Run(async () =>
            //{
            if (allCell.Count == 0)
            {
                //获取所有的货位表的信息
                var _cellRep = await cellCommonRepository.GetCell();
                
                //货位表
                allCell = _cellRep;


                //更新字典的数据结构
                //allCellDict = allCell.ToDictionary(cell => cell.cell_code, cell => cell);
                //allCellDict = new ConcurrentDictionary<string, WCSCELL>(allCell.ToDictionary(cell => cell.cell_code, cell => cell));
                //allCellDict = new ConcurrentDictionary<string, WCSCELL>();
                //foreach (var cell in allCell)
                //{
                //    allCellDict.TryAdd(cell.cell_code, cell);
                //}

                #region 物流线的坐标  
                if (allCell?.Any() == true)
                {
                    //TopPriority
                    //类似于优先执行的空托补给的功能，强制让他先走
                    var TopPriorityTemp = _dictDataRep.AsQueryable().Where(a => a.code == "优先执行").First();
                    if (TopPriorityTemp != null)
                    {
                        TopPriority = TopPriorityTemp.value;
                    }
                    var rukuStart = _dictDataRep.AsQueryable().Where(a => a.code == "入库物流线").First();
                    if (rukuStart != null)
                    {
                        rukuConveyorCellCode = rukuStart.value;
                    }
                    var huikuStart = _dictDataRep.AsQueryable().Where(a => a.code == "回库物流线").First();
                    if (huikuStart != null)
                    {
                        huikuConveyorCellCode = huikuStart.value;
                    }
                    var chukuStart = _dictDataRep.AsQueryable().Where(a => a.code == "出库物流线").First();
                    if (chukuStart != null)
                    {
                        chukuConveyorCellCode = chukuStart.value;
                    }

                    var chaoshiConfigt = _dictDataRep.AsQueryable().Where(a => a.code == "回库任务等待时间").First();
                    if (chaoshiConfig != null)
                    {
                        chaoshiConfig = chaoshiConfigt.value;
                    }


                    ////入库区域能等待车
                    //var rukuAreaCellCode1Temp = _dictDataRep.AsQueryable().Where(a => a.code == "入库区域1层").First();
                    //if (chukuStart != null)
                    //{
                    //    rukuAreaCellCode1 = rukuAreaCellCode1Temp.value;
                    //}
                    ////入库区域能等待车
                    //var rukuAreaCellCode2Temp = _dictDataRep.AsQueryable().Where(a => a.code == "入库区域2层").First();
                    //if (chukuStart != null)
                    //{
                    //    rukuAreaCellCode2 = rukuAreaCellCode2Temp.value;
                    //}
                    ////入库区域能等待车
                    //var rukuAreaCellCode3Temp = _dictDataRep.AsQueryable().Where(a => a.code == "入库区域3层").First();
                    //if (chukuStart != null)
                    //{
                    //    rukuAreaCellCode3 = rukuAreaCellCode3Temp.value;
                    //}
                    ////入库区域能等待车
                    //var rukuAreaCellCode4Temp = _dictDataRep.AsQueryable().Where(a => a.code == "入库区域4层").First();
                    //if (chukuStart != null)
                    //{
                    //    rukuAreaCellCode4 = rukuAreaCellCode4Temp.value;
                    //}
                }
                #endregion

            }

            //  });
        }
        /// <summary>
        /// 返回车当前位置和起点等待区域的交集
        /// </summary>
        /// <param name="cells"></param>
        /// <returns></returns>
        public async Task<int> SomeCellsHaveRmsCount(List<WCSCELL> cells,IServiceProvider serviceProvider)
        {
            IRmsvehiclesRepository rmsvehiclesRepository = serviceProvider.GetService<IRmsvehiclesRepository>();
            var allRms = await rmsvehiclesRepository.GetRMSVehicleList();

            //货位的坐标
            var sameAreaCellCode = cells.Select(a => a.cell_code).Distinct();

            //车的坐标
            var allRmsCode = allRms.Select(a => a.current_cell.Distinct());

            //两者中是否有相同的坐标   返回两集合中的相同元素
            var compareSameValue = sameAreaCellCode.Intersect(allRmsCode);

            return compareSameValue.Count();
        }
        /// <summary>
        /// 将当前货位的同组货位找出来   并且用;拼串 KUn  
        /// update 2.0
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        public string GetGroupCellCodeExceptSelf(WCSCELL cell)
        {
            #region   注释
            //ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            //var wcsCell = await cellCommonRepository.GetCell();
            //// 取出当前货位组对应的货位  除了自己  是货位
            //var sameGroup = wcsCell.Where(a => a.group_cell == cell.group_cell && a.cell_code != cell.cell_code && a.cell_type == 1);
            #endregion

            var sameGroup = GetAllSameGroupExceptSelf(cell.group_cell, cell.cell_code);
            return string.Join(";", sameGroup?.Where(c => !string.IsNullOrWhiteSpace(c.cell_code)).Select(c => c.cell_code) ?? Enumerable.Empty<string>());
            #region  注释
            //if (sameGroup?.Any() == true)
            //{
            //    StringBuilder sb = new StringBuilder();
            //    foreach (var sameGroupCell in sameGroup)
            //    {
            //        sb.Append(sameGroupCell.cell_code).Append(";");
            //    }
            //    return sb.ToString();
            //}
            //else
            //{
            //    return string.Empty;
            //}
            #endregion
        }


        /// <summary>
        /// 两个货位是否相邻，是否相互阻挡  UD 方向
        /// </summary>
        /// <param name="cellCodeOne"></param>
        /// <param name="cellCodeTwo"></param>
        /// <returns></returns>
        public bool IsNearCell(string cellCodeOne, string cellCodeTwo)//,IServiceProvider serviceProvider
        {
           // ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            bool re = false;
            //var cellA = await cellCommonRepository.GetCellFromZXY(cellCodeOne);
            //var cellB = await cellCommonRepository.GetCellFromZXY(cellCodeTwo); 
            var cellA = GetCellFromZXY(cellCodeOne);
            var cellB =GetCellFromZXY(cellCodeTwo);
            if (cellA.group_cell == cellB.group_cell)
            {
                //同组货位，已经考虑同层和同列，只需要考虑Y坐标即可
                var yyy = Math.Abs((int)(cellA.f_y - cellB.f_y));
                if (yyy == 1)
                {
                    //两个货位的Y坐标差1
                    return true;
                }
            }
            return re;
        }



        /// <summary>
        /// 两个货位是否相邻，是否相互阻挡  RL 方向
        /// </summary>
        /// <param name="cellCodeOne"></param>
        /// <param name="cellCodeTwo"></param>
        /// <returns></returns>
        public bool IsNearCellToX(string cellCodeOne, string cellCodeTwo)
        {
            bool re = false;
            var cellA = GetCellFromZXY(cellCodeOne);
            var cellB = GetCellFromZXY(cellCodeTwo);
            if (cellA.group_cell == cellB.group_cell)
            {
                //同组货位，已经考虑同层和同列，只需要考虑Y坐标即可

                var xxx = Math.Abs((int)(cellA.f_x - cellB.f_x));
                if (xxx == 1)
                {
                    //两个货位的X坐标差1
                    return true;
                }
            }
            return re;
        }


        /// <summary>
        /// 检查两个任务，是否同组货位，判断当前任务taskOne，
        /// 是否被otherTask阻挡。如果不阻挡，返回空字符串。如果阻挡，返回阻挡的详细信息。
        /// 用来判断任务顺序的   就是里外货位
        /// Update KUn 2.0 半成品  还能升级
        /// </summary>
        /// <param name="taskOne"></param>
        /// <param name="otherTask"></param>
        /// <returns></returns>
        public async Task<string> CheckTwoTaskABBA(RMSTasks taskOne, RMSTasks otherTask,IServiceProvider serviceProvider)
        {

            #region   容器实例化
            ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            IRmsvehiclesRepository rmsvehiclesRepository = serviceProvider.GetService<IRmsvehiclesRepository>();
            IRMSTaskRepository irmstaskRepository = serviceProvider.GetService<IRMSTaskRepository>();
            #endregion

            var reMessage = string.Empty;

            #region   1.1起点终点相同的任务
            //起点和终点均相同，则认为是同一个任务，同一个任务可以执行
            //if (taskOne.Start_cell == otherTask.Start_cell && taskOne.End_Cell == otherTask.End_Cell)
            if ((taskOne.Start_cell, taskOne.End_Cell) == (otherTask.Start_cell, otherTask.End_Cell))
            {
                return reMessage;
            }
            #endregion

            #region   基础货位属性获取  当前任务和其他任务
            var startCell = GetCellFromZXY(taskOne.Start_cell);
            var endCell = GetCellFromZXY(taskOne.End_Cell);
            var otherStartCell = GetCellFromZXY(otherTask.Start_cell);
            var otherEndCell = GetCellFromZXY(otherTask.End_Cell);
            #endregion

            #region  1.两个入库任务   两个任务去同一个通道 里侧的任务没完成  外侧任务不能去送 Update KUn 2.0（入库和移库）  OK

            //这个是取入库任务
            //1.按深度进行判断 单深度 和 双深度
            //2.单深度的  单深 入库任务是同组货位的 里面的先走  
            //if (otherEndCell.group_cell == endCell.group_cell && endCell.group_cell != null)
            if (endCell?.group_cell is { } cellGroup && cellGroup == otherEndCell?.group_cell)
            {
                bool curTaskNeedWait = false;
                bool nextDoorCurTaskNeedWait = false;

                #region    汇总全局WMS下发2终点一样的校验
                if (otherEndCell.cell_code == endCell.cell_code && endCell.cell_type == 1)
                {
                    reMessage = "两个任务的终点货位相同，无法执行，请人工处理。" + "任务1条码：" + taskOne.pallet_barcode + ";任务2条码：" + otherTask.pallet_barcode;
                    return reMessage;
                }
                #endregion

                #region   1.单进深 左上角 和 左下角 原点的写法 ok
                //1.1单进深，y小的是外侧货位 要判断方向  通用写法  适配所有地图
                //在货位表定义的货位组  两侧都能入的定义成双进深的     只有一侧定义成单进深00-00-00
                //if (endCell.group_cell.Contains("#") == false && endCell.group_cell.Length < 10)

                //需要判断当前货位的方向   利用数据库中 GroupDirection 进行判断  方向 ，r=1向右，L=2左，u=4上，d=8下
                if (endCell?.group_cell is { } g && g.Length < 10 && g.IndexOf('#') == -1)
                {
                    if (endCell.cell_type == 10 && endCell.double_fork == 1)
                    {
                    }
                    else
                    {
                        #region  1.判断任务对比 单进深的 里侧货位先选车
                        //Update Kun  优化后  O(1) 写法
                        var curX = endCell.f_x;
                        var curY = endCell.f_y;
                        var tarX = otherEndCell.f_x;
                        var tarY = otherEndCell.f_y;
                        //UD - 原点在左上角
                        //RL - 原点在左下角
                        curTaskNeedWait = endCell.ChannelDirection?.ToUpper() switch
                        {
                            "U" => curY > tarY,
                            "D" => curY < tarY,
                            "R" => curX < tarX,
                            "L" => curX > tarX,
                            _ => false
                        };
                        #endregion

                        #region  2.选车部分隔壁货位组  
                        string strNextDoorCell = string.Empty;
                        //在判断下通道方向隔壁货位是否无货 并且无任务
                        //原点左上角UD
                        //原点左下角RL
                        if (endCell.ChannelDirection?.ToUpper() == "U")
                        {
                            strNextDoorCell = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y - 1:D2}";
                        }
                        else if (endCell.ChannelDirection?.ToUpper() == "D")
                        {
                            strNextDoorCell = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y + 1:D2}";
                        }
                        else if (endCell.ChannelDirection?.ToUpper() == "R")
                        {
                            strNextDoorCell = $"{endCell.f_z:D2}-{endCell.f_x + 1:D2}-{endCell.f_y:D2}";
                        }
                        else if (endCell.ChannelDirection?.ToUpper() == "L")
                        {
                            strNextDoorCell = $"{endCell.f_z:D2}-{endCell.f_x - 1:D2}-{endCell.f_y:D2}";
                        }

                        var cellNextDoorCell = GetCellFromZXY(strNextDoorCell);
                        if (cellNextDoorCell != null)
                        {
                            var isHaveGoodsSingle = await cellCommonRepository.isHaveStockOrNoTask(strNextDoorCell);
                            var executeTaskCountSingle = await irmstaskRepository.taskEndpointsArrHere(strNextDoorCell);
                            if (isHaveGoodsSingle == 0 && executeTaskCountSingle == 0)
                            {
                                nextDoorCurTaskNeedWait = true;
                            }

                        }
                        #endregion

                        #region 老咕噜棒子 注释
                        //if (endCell.ChannelDirection.Equals("U"))
                        //{
                        //    if (endCell.f_y > otherEndCell.f_y)
                        //    {
                        //        //当前入库任务终点是外侧货位，当前任务需要等待
                        //        curTaskNeedWait = true;
                        //    }
                        //}
                        //else if (endCell.ChannelDirection.Equals("D"))
                        //{
                        //    if (endCell.f_y < otherEndCell.f_y)
                        //    {
                        //        //当前入库任务终点是外侧货位，当前任务需要等待
                        //        curTaskNeedWait = true;
                        //    }
                        //}
                        //else if (endCell.ChannelDirection.Equals("R"))
                        //{
                        //    if (endCell.f_x < otherEndCell.f_x)
                        //    {
                        //        curTaskNeedWait = true;
                        //    }

                        //}
                        //else if (endCell.ChannelDirection.Equals("L"))
                        //{
                        //    if (endCell.f_x > otherEndCell.f_x)
                        //    {
                        //        curTaskNeedWait = true;
                        //    }
                        //}
                        #endregion
                    }

                }

                #endregion

                #region 2. 双进深 上下 和 左右两侧都能进入的 OK
                //选车部分逻辑修改优化成适配版本
                //1.先判断 当前货位组 是否有货
                //2.当前货位组无货情况
                //2.1 无货 判断当前谁跟货位组长度均之差值最小 差值小的先选车 OK
                //2.2补充  发送任务时候，发现有深度跟自己一样或者比自己小的 去等待的小黑屋
                //无货 时候  当时有当前货位组的选车的任务，要大于3才能再选
                //3.有货  判断当前任务隔壁位置有没有货，有货的选车
                //4.隔壁货位没货的判断有没有隔壁任务已经执行到送货步骤了，执行到了在选车
                //if (endCell.group_cell.Contains("#") == true && endCell.group_cell.Length > 10)
                //z-x-y
                if (endCell.group_cell is { Length: > 10 } str && !string.IsNullOrWhiteSpace(str) && str.Contains("#"))
                {
                    var curX = endCell.f_x;
                    var curY = endCell.f_y;
                    var tarX = otherEndCell.f_x;
                    var tarY = otherEndCell.f_y;
                    var JudgmentCurValue = 0;
                    var JudgmentOtherValue = 0;

                    var sameStock = await cellCommonRepository.isHaveStockSameGroup(str);
                    //有货 直接判断隔壁  不判断传进来点任务
                    if (sameStock?.Any() == true)
                    {
                        //1.判断有没有隔壁任务已经执行到送货步骤了
                        //2.先判断送货终点隔壁有没有货 没货不选车  这2条件是都不满足
                        //逻辑通过当前终点货位取隔壁货位 
                        string strNextDoorReduce = string.Empty;
                        string strNextDoorAdd = string.Empty;

                        if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            strNextDoorReduce = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y - 1:D2}";
                            strNextDoorAdd = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y + 1:D2}";
                        }
                        //else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                        //{
                        //    strNextDoorReduce = $"{endCell.f_z:D2}-{endCell.f_x - 1:D2}-{endCell.f_y:D2}";
                        //    strNextDoorAdd = $"{endCell.f_z:D2}-{endCell.f_x + 1:D2}-{endCell.f_y:D2}";
                        //}
                        //update KUn 2.0 校验当前货位存在不  并且不是轨道
                        var cellNextDoorCell = GetCellFromZXY(strNextDoorReduce);
                        if (cellNextDoorCell == null || cellNextDoorCell?.cell_type == 10)
                        {
                            strNextDoorReduce = "-";
                        }
                        var cellstrNextDoorAdd = GetCellFromZXY(strNextDoorAdd);
                        if (cellstrNextDoorAdd == null || cellstrNextDoorAdd?.cell_type == 10)
                        {
                            strNextDoorAdd = "-";
                        }


                        //查询当前隔壁货位都没货
                        var isHaveGoods = await cellCommonRepository.isHaveStockOrNoTask(strNextDoorReduce, strNextDoorAdd);

                        if (isHaveGoods == 0)//&& (strNextDoorAdd !="-"|| strNextDoorReduce !="-")
                        {
                            //隔壁货位有没有正在执行，执行步骤大于等于3的  
                            //没有=>不执行
                            var executeTaskCount = await irmstaskRepository.taskEndpointsArrHere(strNextDoorReduce, strNextDoorAdd);
                            if (executeTaskCount == 0)
                            {
                                if (otherEndCell.cell_code == strNextDoorReduce || otherEndCell.cell_code == strNextDoorAdd)
                                {
                                    curTaskNeedWait = true;
                                }
                                else
                                {
                                    nextDoorCurTaskNeedWait = true;
                                }
                            }
                        }
                    }
                    else
                    {
                        #region   1.通道组无货 先比当前任务
                        //无货  判断有无无货但是有任务的
                        var parts = endCell.group_cell.Split('#');
                        var num1 = 0;
                        var num2 = 0;
                        if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            num1 = int.Parse(parts[0].Split('-').Last());
                            num2 = int.Parse(parts[1].Split('-').Last());
                            JudgmentCurValue = curY;
                            JudgmentOtherValue = tarY;
                        }
                        else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            if (parts[0]?.Split('-') is { Length: >= 2 } a1) { int.TryParse(a1[^2], out num1); }
                            if (parts[1]?.Split('-') is { Length: >= 2 } a2) { int.TryParse(a2[^2], out num2); }
                            JudgmentCurValue = curX;
                            JudgmentOtherValue = tarX;
                        }

                        int groupSize = GetNearValueToBorderAvg_OneLine(num1, num2, JudgmentCurValue, JudgmentOtherValue);

                        if (groupSize != JudgmentCurValue)
                        {
                            curTaskNeedWait = true;
                        }
                        #endregion

                        #region  2.选车部分检查隔壁货位
                        //判断下当前货位的隔壁是否有正在执行的没执行到步骤3的任务
                        string strNextDoorReduce = string.Empty;
                        string strNextDoorAdd = string.Empty;

                        if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            strNextDoorReduce = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y - 1:D2}";
                            strNextDoorAdd = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y + 1:D2}";
                        }
                        else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            strNextDoorReduce = $"{endCell.f_z:D2}-{endCell.f_x - 1:D2}-{endCell.f_y:D2}";
                            strNextDoorAdd = $"{endCell.f_z:D2}-{endCell.f_x + 1:D2}-{endCell.f_y:D2}";
                        }
                        var executeTaskCount = await irmstaskRepository.taskEndpointsArrHereUnderThree(strNextDoorReduce, strNextDoorAdd);
                        if (executeTaskCount > 0)
                        {
                            nextDoorCurTaskNeedWait = true;
                        }
                        #endregion
                    }
                }
                #endregion

                #region   校验
                const string MsgTemplate1 = "当前任务终点货位组，存在里侧货位{0}的入库或倒库任务{1}未完成。请等待。";
                const string MsgTemplate2 = "当前任务终点货位组，存在当前货位{0}的里侧货位有执行中任务或者WMS分配空洞。请等待。";
                var cellCode1 = otherEndCell?.cell_code ?? "未知货位";
                var barcode = otherTask?.pallet_barcode ?? "未知条码";
                var cellCode2 = endCell?.cell_code ?? "未知货位";
                if (curTaskNeedWait == true)
                {
                    //reMessage = "当前任务终点货位组，存在里侧货位" + otherEndCell.cell_code + "的入库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。";
                    //reMessage = string.Format(MsgTemplate1, cellCode1, barcode); &&
                    if ( otherTask.task_kind !=1)
                    {
                        reMessage = string.Format(MsgTemplate1, cellCode1, barcode);
                    }
                    else if (otherTask.status >= 3 && otherTask.task_kind == 1 && string.IsNullOrWhiteSpace(startCell.cell_code_wms))
                    {
                        reMessage = string.Format(MsgTemplate1, cellCode1, barcode);
                    }
                   
                }
                else if (nextDoorCurTaskNeedWait)
                {
                    if (taskOne.status ==1 && taskOne.task_kind == 1)
                    {
                        //reMessage = "当前任务终点货位组，存在里当前货位" + endCell.cell_code + "的里侧货位有执行中任务或者WMS分配空洞。请等待。";
                        //reMessage = string.Format(MsgTemplate2, cellCode2);
                    }
                    else
                    {
                        //reMessage = "当前任务终点货位组，存在里当前货位" + endCell.cell_code + "的里侧货位有执行中任务或者WMS分配空洞。请等待。";
                        reMessage = string.Format(MsgTemplate2, cellCode2);
                    }
                   
                }
                //Update KUn 2.0 入库得不能堵库口 
                if ((curTaskNeedWait == true|| nextDoorCurTaskNeedWait) &&!string.IsNullOrWhiteSpace(startCell.cell_code_wms) && startCell.cell_type == 10 && startCell.double_fork == 1)
                {
                    #region 起点是物流线的入库任务，可以分车，可以取货，不能送货
                    if (taskOne.status == 3 && otherTask.status !=0)
                    {
                        reMessage = "当前任务终点货位组，存在里侧货位" + otherEndCell.cell_code + "的入库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。当前任务去小黑屋。";

                    }
                    #endregion
                }
               

                #endregion
            }

            #endregion

            #region  2.两个出库任务  不去小黑屋  Update KUn 2.0 (出库和移库)
            //出库WMS必然严格控制顺序 所以不做隔壁货位判断  只判断任务，下错了 路径不通咱也不走

            if (startCell.group_cell is not null && otherStartCell?.group_cell == startCell.group_cell)
            {
                bool curTaskNeedWait = false;

                #region  防御 
                if (otherStartCell.cell_code == startCell.cell_code && startCell.cell_type == 1)
                {
                    reMessage = "两个任务的起点货位相同，无法执行，请人工处理。" + "任务1：" + taskOne.pallet_barcode + ";任务2：" + otherTask.pallet_barcode;
                    return reMessage;

                }
                #endregion

                #region 1.单进深 等外侧执行到步骤3在进行选车   OK
                if (startCell?.group_cell is { Length: < 10 } groupCell && !groupCell.Contains("#"))
                {
                    //上下 左上角原点
                    //左右 左下角原点

                    //不判断邻居货位的原因是 会判断路径通不通，WMS下的有问题的不进行选车

                    #region  老咕噜棒子
                    //1.先判断任务  
                    //if (startCell.ChannelDirection.Equals("U"))
                    //{

                    //    if (startCell.f_y < otherStartCell.f_y)
                    //    {
                    //        //当前出库任务起点是里侧货位，当前任务需要等待
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    //else if (startCell.ChannelDirection.Equals("D"))//下
                    //{
                    //    if (startCell.f_y > otherStartCell.f_y)
                    //    {
                    //        //当前出库任务起点是里侧货位，当前任务需要等待
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    //else if (startCell.ChannelDirection.Equals("R"))//右
                    //{
                    //    if (startCell.f_x > otherStartCell.f_x)
                    //    {
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    //else if (startCell.ChannelDirection.Equals("L"))
                    //{
                    //    if (startCell.f_x < otherStartCell.f_x)
                    //    {
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    #endregion

                    #region  1.判断任务顺序 单进深
                    curTaskNeedWait = startCell.ChannelDirection switch
                    {
                        "U" => startCell.f_y < otherStartCell.f_y,  // 上：y更小则等待
                        "D" => startCell.f_y > otherStartCell.f_y,  // 下：y更大则等待
                        "R" => startCell.f_x > otherStartCell.f_x,  // 右：x更大则等待
                        "L" => startCell.f_x < otherStartCell.f_x,  // 左：x更小则等待
                        _ => false  // 非U/D/R/L方向，默认不等待
                    };
                    #endregion

                }
                #endregion

                #region  2.双进深 ook
                //2.2双进深  逻辑应该是适配的  可调整的看出库口方向 调整大于小于  可以做配置项 设置 date表 
                //if (startCell.group_cell.Contains("#") == true && startCell.group_cell.Length > 10)
                //if (startCell.group_cell is not null && startCell.group_cell.Length > 10 && startCell.group_cell.IndexOf('#') != -1)
                if (startCell.group_cell is { Length: > 10 } s && s.IndexOf('#') != -1)
                {
                    #region   老咕噜棒子
                    //var IsNearCellBool =  IsNearCell(startCell.cell_code, otherStartCell.cell_code);//,serviceProvider
                    ////1.是相邻货位   2.出库不是相邻货位 不进行判断
                    //if (IsNearCellBool == true)
                    //{
                    //    //相邻货位  出库任务    想法是 出库点在地图下面  所以按往下走  往下走拐点少
                    //    //1.先判断当前货位是不是外侧货位  不是外侧货位，存在里侧货位，   当前货位Y小 则不执行  
                    //    //2.相邻货位  当前货位是里侧货位  另一个任务是外侧货位 当前任务需要等待

                    //    if (startCell.group_cell.Contains(startCell.cell_code) == false && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == false)
                    //    {
                    //        if (startCell.f_y >otherStartCell.f_y)
                    //        {
                    //            curTaskNeedWait = true;
                    //        }
                    //    }

                    //    if (startCell.group_cell.Contains(startCell.cell_code) == false && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == true)
                    //    {
                    //        curTaskNeedWait = true;

                    //    }
                    //}
                    #endregion

                    #region  左上角原点  Y 方向判断  左下角原点 X 方向
                    var parts = startCell.group_cell.Split('#');
                    var num1 = 0;
                    var num2 = 0;
                    var result = 0;

                    //原点在左上角 
                    //上下深度
                    if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                    {
                        num1 = int.Parse(parts[0].Split('-').Last());
                        num2 = int.Parse(parts[1].Split('-').Last());
                        result = Math.Abs(num2 - num1) + 1;
                    }
                    else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))//左右深度
                    {

                        if (parts[0]?.Split('-') is { Length: >= 2 } a1) { int.TryParse(a1[^2], out num1); }
                        if (parts[1]?.Split('-') is { Length: >= 2 } a2) { int.TryParse(a2[^2], out num2); }
                        result = Math.Abs(num2 - num1) + 1;
                    }


                    int low = 0;
                    int[] numbers = new int[result];

                    low = Math.Min(num1, num2);
                    for (int i = 0; i < result; i++)
                    {
                        numbers[i] = low + i;
                    }

                    // 拆分奇数货位（正向）、偶数货位（反向）不穿插
                    var oddRacks = numbers.Where(n => n % 2 == 1).OrderBy(n => n).ToList(); // 奇数货位正向
                    var evenRacks = numbers.Where(n => n % 2 == 0).OrderByDescending(n => n).ToList(); // 偶数货位反向

                    Dictionary<int, int> rackToOrderMap = new Dictionary<int, int>();
                    int lastOddOrder = 0;
                    for (int i = 0; i < oddRacks.Count; i++)
                    {
                        int oddOrder = 2 * i + 1;
                        //rackToOrderMap[oddRacks[i]] = oddOrder;
                        rackToOrderMap[numbers[i]] = oddOrder;
                        lastOddOrder = oddOrder;
                    }


                    //偶数 他妈的写麻了 全是这种傻逼逻辑
                    int evenCount = evenRacks.Count;
                    int evenStartOrder = lastOddOrder + 1;
                    int maxValidEvenCount = (evenStartOrder - 2) / 2 + 1;
                    if (evenCount > maxValidEvenCount)
                    {
                        evenStartOrder = 2 * evenCount; // evenCount≥2的偶数
                    }
                    if (evenStartOrder % 2 != 0)
                    {
                        evenStartOrder += 1;
                    }

                    for (int i = 0; i < evenCount; i++)
                    {
                        int evenOrder = evenStartOrder - 2 * i;
                        //rackToOrderMap[evenRacks[i]] = evenOrder;
                        rackToOrderMap[numbers[i + oddRacks.Count]] = evenOrder;
                    }


                    int index = Array.IndexOf(numbers, startCell.f_y);
                    int orderSelf = index >= 0 && rackToOrderMap.ContainsKey(startCell.f_y) ? rackToOrderMap[startCell.f_y] : -1;

                    int indexAnother = Array.IndexOf(numbers, otherStartCell.f_y);
                    int orderanother = indexAnother >= 0 && rackToOrderMap.ContainsKey(otherStartCell.f_y) ? rackToOrderMap[otherStartCell.f_y] : -1;



                    #region  老咕噜棒子
                    //int index = Array.IndexOf(numbers, startCell.f_y);
                    //int orderSelf = -1;
                    //if (index <= 2)
                    //{
                    //    int n = index + 1;
                    //    orderSelf = 2 * n - 1;

                    //}
                    //else
                    //{
                    //    int n = index + 1;
                    //    orderSelf = 2 * (result - n + 1);
                    //}
                    //int indexAnother = Array.IndexOf(numbers, otherStartCell.f_y);
                    //int orderanother = -1;
                    //if (indexAnother <= 2)
                    //{
                    //    int n = indexAnother + 1;
                    //    orderanother = 2 * n - 1;

                    //}
                    //else
                    //{
                    //    int n = indexAnother + 1;
                    //    orderanother = 2 * (result - n + 1);
                    //}
                    #endregion


                    int absoluteDifferenceY = 0;
                    //int absoluteDifference = Math.Abs(orderSelf - orderanother);
                    if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                    {
                        absoluteDifferenceY = Math.Abs(startCell.f_y - otherStartCell.f_y);
                    }
                    else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                    {
                        absoluteDifferenceY = Math.Abs(startCell.f_x - otherStartCell.f_x);
                    }

                    //相邻的不让走  不相邻能通就选车走就完事
                    if (orderSelf > orderanother && absoluteDifferenceY <= 2 && Math.Abs(index - indexAnother) == 1)
                    {
                        curTaskNeedWait = true;
                    }
                    #region
                    //if (orderSelf > orderanother && (absoluteDifference <= 2 && absoluteDifferenceY <= 2))
                    //{
                    //    curTaskNeedWait = true;
                    //}
                    //if (taskOne.task_kind >= 2 && taskOne.status >= 1 && otherTask.Rms_no == 0 && curTaskNeedWait)
                    //{
                    //    curTaskNeedWait = false;
                    //}
                    #endregion
                    #endregion
                }

                #endregion

                #region   校验
                //做判断  这两个出库任务- 执行到送货步骤 就不做顺序限制了   取货之前的步骤限制Update KUn 2.0
                if (curTaskNeedWait == true && otherTask.Rms_Id !=0 && otherTask.Rms_no !=0 && taskOne.status <3)
                {

                    const string ReMessageTemplate = "当前任务起点货位组，存在外侧货位{0}的出库或倒库任务{1}未取成。{2}";
                    const string Suffix_Default = "请等待。";
                    const string Suffix_VehicleNotLeave = "外侧货位的四向车未离开货位组。请等待。";
                    var cellCode = otherStartCell?.cell_code ?? "未知货位";
                    var palletBarcode = otherTask?.pallet_barcode ?? "未知条码";

                    //出库还需要判断外侧任务是否已取货完成
                    //1.如果限制当前选车的任务是步骤大于3的就不限制了，执行送货步骤的就是离开的，所以不限制别人
                    //Update KUn 2.0
                    //if (otherTask.status < 3)
                    if (otherTask.status > 0 && otherTask.status < 3)
                    {
                        //reMessage = "当前任务起点货位组，存在外侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。请等待。";

                        reMessage = string.Format(ReMessageTemplate, cellCode, palletBarcode, Suffix_Default);
                    }

                    //小车导航去终点 是已经离开当前货位组的可以执行  没离开的不不能动
                    //车已经不在当前货位组了，就可以执行选车了，不能等后续任务都完成
                    //Update KUn 2.0
                    if (otherTask.status == 3)
                    {
                        //车不在此货位组 
                        var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                        //var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
                        var otherTaskRmsCell = GetCellFromZXY(otherTaskRms.current_cell);
                        if (otherTaskRmsCell.group_cell == startCell.group_cell)
                        {
                            ////reMessage = "当前任务起点货位组，存在外侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。外侧货位的四向车未离开货位组。请等待。";

                            //reMessage = string.Format(ReMessageTemplate, cellCode, palletBarcode, Suffix_VehicleNotLeave);
                            var thisTaskRms = await rmsvehiclesRepository.GetRmsVehicle(taskOne.Rms_no);
                            var thisTaskRmsCell = GetCellFromZXY(thisTaskRms.current_cell);
                            if (thisTaskRmsCell.group_cell == startCell.group_cell)
                            {
                                reMessage = string.Format(ReMessageTemplate, cellCode, palletBarcode, Suffix_VehicleNotLeave);
                            }

                        }
                    }
                }



























                #endregion
            }
            #endregion

            #region    3.当前任务是入库   另一个是出库   有去   小黑屋    小黑屋是个骚东西
            //3.当前任务入库，另一个任务出库；
            //入库 就看终点通道  出库看起点通道
            //if (endCell.group_cell == otherStartCell.group_cell && endCell.group_cell != null)
            if (endCell?.group_cell is { } group && group == otherStartCell?.group_cell)
            {
                bool curTaskNeedWait = false;

                #region 防御性编程 入库终点  不能 是出库的起点  校验WMS下发的任务
                if (otherStartCell.cell_code == endCell.cell_code && endCell.cell_type == 1)
                {
                    //reMessage = "当前入库任务的终点货位和出库任务的起点货位相同，无法执行，请人工处理。" + "入库任务1：" + taskOne.pallet_barcode + ";出库任务任务2：" + otherTask.pallet_barcode;

                    reMessage = string.Format(
                        "当前入库任务的终点货位和出库任务的起点货位相同，无法执行，请人工处理。入库任务1：%s; 出库任务2：%s",
                        taskOne.pallet_barcode,
                        otherTask.pallet_barcode
                    );
                    return reMessage;
                }
                #endregion

                #region   单进深
                //1.单进深 有出库任务的通道入库任务等待
                //1.当前入库  2.其他任务是出库
                //3.1单进深  当前入库任务和出库任务是同一个通道  当前入库任务就不能执行   等出库任务执行完事在执行入库

                //3.1 当前入库  另一个出库  这种入库等待
                if (endCell.group_cell.Length < 10 && endCell.group_cell.Contains("#") == false)
                {
                    //当前入库任务是入库任务，则当前任务需要等待，另一个任务出库取货完成
                    curTaskNeedWait = true;
                }

                #endregion

                #region    双进深
                //3.2双进深
                if (endCell.group_cell.Length > 10 && endCell.group_cell.Contains("#") == true)
                {


                    //判断是不是相邻货位  Update KUn 2.0 增加了X 方向，以前只有Y方向
                    var IsNearCellBool = false;

                    if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                    {

                        IsNearCellBool = IsNearCell(endCell.cell_code, otherStartCell.cell_code);//,serviceProvider
                    }
                    else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                    {
                        IsNearCellBool = IsNearCellToX(endCell.cell_code, otherStartCell.cell_code);
                    }

                    //1.相邻货位  1.1 入库任务如果是外侧货位   当前入库任务不能执行    车比货位大
                    //2.入库任务不是外侧货位  是不是外侧货位 出库任务都得先执行  限制一个通道只能有一台车
                    //3.先出的任务是<3 和=3 做判断

                    //3.2 相邻的肯定不能走  但是相邻的如果步骤是3了并且出库
                    if (IsNearCellBool == true)
                    {
                        curTaskNeedWait = true;
                    }
                    #region 注释
                    //不相邻的 我决定让他2人就往里干撞不了就是了
                    //else
                    //{
                    //    //不相邻的货位  都是外侧货位就不限制了   Update KUn 2.0 
                    //    //
                    //    //不是相邻货位  如果都是外侧货位 就互相不限制
                    //    //其他的限制一个通道只能进1台车  会有车跑过头 就撞了
                    //    if (endCell.group_cell.Contains(endCell.cell_code) == true && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == true)
                    //    {
                    //        curTaskNeedWait = false;
                    //    }
                    //    else
                    //    {
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    #endregion
                }

                if (curTaskNeedWait == true)
                {

                    #region  区分是子轨还是不是子轨  Update KUn 2.0
                    //是道路 并且 子轨
                    if (startCell.cell_code_wms != null && startCell.cell_type == 10 && startCell.double_fork == 1)
                    {
                        #region 起点是物流线的入库任务，可以分车，可以取货，不能送货
                        // 判断出库的另一个任务 还在当前货位组
                        if (taskOne.status >= 3)
                        {
                            //另一台出库任务执行到送货动作 
                            //if (otherTask.status < 3)
                            if (otherTask.status < 3 && otherTask.Rms_no != 0)
                            {
                                reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
                            }
                            //else
                            else if (otherTask.status >= 3)
                            {
                                //判断下另一个车当前位置 是不是还在货位组里
                                var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                                var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
                                if (otherTaskRmsCell.group_cell == endCell.group_cell)
                                {
                                    reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
                                }
                            }
                        }
                        #endregion
                    }
                    else
                    {
                        //起点不是物流线的倒库任务，不能分车   这种不互相堵车  等着就行  移库的堵着的话口急
                        reMessage = "当前任务终点货位组，存在里侧货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。";

                    }
                    #endregion

                    #region  注释
                    // if (otherTask.status < 3)
                    // {

                    //#region  区分是子轨还是不是子轨 
                    ////是道路 并且 子轨
                    //if (startCell.cell_code_wms != null && startCell.cell_type == 10 && startCell.double_fork == 1)
                    //{
                    //    #region 起点是物流线的入库任务，可以分车，可以取货，不能送货
                    //    // 判断出库的另一个任务 还在当前货位组
                    //    if (taskOne.status >= 3)
                    //    {
                    //        //另一台出库任务执行到送货动作 
                    //        if (otherTask.status < 3)
                    //        {
                    //            reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
                    //        }
                    //        else
                    //        {
                    //            //判断下另一个车当前位置 是不是还在货位组里
                    //            var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                    //            var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
                    //            if (otherTaskRmsCell.group_cell == endCell.group_cell)
                    //            {
                    //                reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
                    //            }
                    //        }
                    //    }
                    //    #endregion
                    //}
                    //else
                    //{
                    //    //起点不是物流线的倒库任务，不能分车   这种不互相堵车  等着就行  移库的堵着的话口急
                    //    reMessage = "当前任务终点货位组，存在里侧货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。";

                    //}
                    //#endregion

                    // }

                    //if (otherTask.status == 3)
                    //{
                    //    //车不在此货位组  当前车还在当前通道
                    //    var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                    //   // var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
                    //    var otherTaskRmsCell = GetCellFromZXY(otherTaskRms.current_cell);
                    //    if (otherTaskRmsCell.group_cell == endCell.group_cell)
                    //    {
                    //        reMessage = "当前任务终点货位组，存在里侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。里侧货位的四向车未离开货位组。请等待。";
                    //    }
                    //}

                    #endregion
                }
                #endregion
            }
            #endregion

            #region  4.当前任务出库 另一个任务是入库 Update KUn2.0
            //4.当前任务出库，另一个任务入库；
            //当前任务是入库   另一个是出库
            if (startCell.group_cell != null && startCell.group_cell == otherEndCell.group_cell)
            {
                #region 这种情况不需要判断，只要执行就可以了。
                //bool curTaskNeedWait = false;
                if (otherEndCell.cell_code == startCell.cell_code && endCell.cell_type == 1)
                {
                    reMessage = "任务1的起点和任务2的终点货位相同，无法执行，请人工处理。" + "任务1：" + taskOne.pallet_barcode + ";任务2：" + otherTask.pallet_barcode;
                    return reMessage;
                }
                #region  注释
                ////4.1单进深
                //if (startCell.GroupCode.Contains("#") == false && startCell.GroupCode.Length < 10)
                //{

                //}
                ////4.2双进深
                //if (startCell.GroupCode.Contains("#") == true && startCell.GroupCode.Length > 10)
                //{
                //    //是相邻货位
                //    if (IsNearCell(startCell.CellCode, otherEndCell.CellCode) == true)
                //    {
                //        //三货位组
                //        if (RmsInit.GetSameGroupCellCount(startCell) == 3)
                //        {

                //        }

                //        //四货位组
                //        if (RmsInit.GetSameGroupCellCount(startCell) == 4)
                //        {

                //        }
                //    }
                //}

                //if (curTaskNeedWait == true)
                //{
                //    reMessage = "当前任务终点货位组，其他货位" + otherEndCell.CellCode + "存在出库或倒库任务" + otherTask.PalletBarcode + "未取货。请等待。";

                //}
                #endregion
                #endregion
            }
            #endregion

            #region  5.提升优先级  选车优先级的，不是执行的  选车优先级提升至 30 Update KUn 2.0
            //if (string.IsNullOrEmpty(reMessage) == false)
            //{
            //    //Update KUn 2.0 判断出的其他任务阻挡当前任务 把优先级提高干 如果其他任务阻挡了当前任务，则提高其他任务的优先级
            //    if (otherTask.status == 0 && otherTask.task_level < 30)
            //    {
            //        otherTask.task_level = 30;
            //        await irmstaskRepository.UpdateAsyncTaskLevel(otherTask);
            //    }
            //}
            #endregion

            #region 老咕噜棒子
            //ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            //IRmsvehiclesRepository rmsvehiclesRepository = serviceProvider.GetService<IRmsvehiclesRepository>();
            //IRMSTaskRepository irmstaskRepository = serviceProvider.GetService<IRMSTaskRepository>();
            //var reMessage = string.Empty;

            ////瞎写的  不可能进
            //if (taskOne.Start_cell == otherTask.Start_cell && taskOne.End_Cell == otherTask.End_Cell)
            //{
            //    //起点和终点均相同，则认为是同一个任务，同一个任务可以执行
            //    return reMessage;
            //}

            ////var startCell = await cellCommonRepository.GetCellFromZXY(taskOne.Start_cell);
            ////var endCell = await cellCommonRepository.GetCellFromZXY(taskOne.End_Cell);
            ////var otherStartCell = await cellCommonRepository.GetCellFromZXY(otherTask.Start_cell);
            ////var otherEndCell = await cellCommonRepository.GetCellFromZXY(otherTask.End_Cell);


            //var startCell = GetCellFromZXY(taskOne.Start_cell);
            //var endCell = GetCellFromZXY(taskOne.End_Cell);
            //var otherStartCell = GetCellFromZXY(otherTask.Start_cell);
            //var otherEndCell =GetCellFromZXY(otherTask.End_Cell);

            //#region  1.两个入库任务   两个任务去同一个通道 里侧的任务没完成  外侧任务不能去送   去送就得设置待命点 直接让车去待命点  去小黑屋
            ////1.两个入库，当前任务的终点货位是外侧货位，则当前任务不能执行
            ////先判断任务是不是同组货位   入库任务判断终点位置
            ////这个判断全是入库
            //if (otherEndCell.group_cell == endCell.group_cell && endCell.group_cell != null)
            //{
            //    bool curTaskNeedWait = false;

            //    #region    汇总全局WMS下发2终点一样的校验
            //    if (otherEndCell.cell_code == endCell.cell_code && endCell.cell_type == 1)
            //    {
            //        reMessage = "两个任务的终点货位相同，无法执行，请人工处理。" + "任务1：" + taskOne.pallet_barcode + ";任务2：" + otherTask.pallet_barcode;
            //        return reMessage;

            //    }
            //    #endregion


            //    //1.1单进深，y小的是外侧货位 要判断方向  通用写法  适配所有地图
            //    //在货位表定义的货位组  两侧都能入的定义成双进深的     只有一侧定义成单进深
            //    if (endCell.group_cell.Contains("#") == false && endCell.group_cell.Length < 10)
            //    {
            //        //需要判断当前货位的方向   利用数据库中 GroupDirection 进行判断  方向 ，r=1向右，L=2左，u=4上，d=8下
            //        if (endCell.ChannelDirection.Equals("U"))
            //        {
            //            if (endCell.f_y > otherEndCell.f_y)
            //            {
            //                //当前入库任务终点是外侧货位，当前任务需要等待
            //                curTaskNeedWait = true;
            //            }
            //        }
            //        else if (endCell.ChannelDirection.Equals("D"))
            //        {
            //            if (endCell.f_y < otherEndCell.f_y)
            //            {
            //                //当前入库任务终点是外侧货位，当前任务需要等待
            //                curTaskNeedWait = true;
            //            }
            //        }
            //    }

                
            //    //1.2双进深  左右2侧都能进的
            //    if (endCell.group_cell.Contains("#") == true && endCell.group_cell.Length > 10)
            //    {
            //        #region 不通用注释
            //        //判断是不是相邻货位
            //        //var IsNearCellValue =  IsNearCell(endCell.cell_code, otherEndCell.cell_code);//,serviceProvider
            //        ////是相邻货位
            //        //if (IsNearCellValue == true)
            //        //{
            //        //    // var sameGroupCell = await cellCommonRepository.GetSameGroupCellCount(endCell);
            //        //    //三货位组
            //        //    // 1.当前任务是外侧边货位 ，2.存在一个比他小的不是外侧边货位的    ，或者比他大不是外侧货位的  当前任务都等待
            //        //    //2.当前货位不是外侧货位， 找出当前通道都不是外侧货位的 先整小
            //        //    if (endCell.group_cell.Contains(endCell.cell_code) == false && endCell.f_y > otherEndCell.f_y && endCell.group_cell.Contains(otherEndCell.cell_code) == false)
            //        //    {
            //        //        curTaskNeedWait = true;
            //        //    }
            //        //    //当前坐标是外侧货位 就不能先执行
            //        //    if (endCell.group_cell.Contains(endCell.cell_code) == true)
            //        //    {
            //        //        curTaskNeedWait = true;
            //        //    }
            //        //}
            //        //else
            //        //{
            //        //    if (endCell.group_cell.Contains(endCell.cell_code) == true || endCell.group_cell.Contains(otherEndCell.cell_code) == true)
            //        //    {
            //        //        //两人都是外侧货位的  不管  随便各走各的

            //        //        //自己是外侧  另一个不是的 先走另一个
            //        //        if (endCell.group_cell.Contains(endCell.cell_code) == true && endCell.group_cell.Contains(otherEndCell.cell_code) == false)
            //        //        {
            //        //            curTaskNeedWait = true;
            //        //        }

            //        //        //自己不是外侧另一个是的 自己可以走 不管
            //        //    }
            //        //    else
            //        //    {
            //        //        //不是相邻货位 但是 是同一个通道  算下差值  差2个以上的让大的先走
            //        //        var yyy = Math.Abs((int)(endCell.f_y - otherEndCell.f_y)  );
            //        //        if (yyy >= 2 && endCell.f_y > otherEndCell.f_y && endCell.group_cell.Contains(otherEndCell.cell_code) == false && endCell.group_cell.Contains(endCell.cell_code) == false)
            //        //        {
            //        //            curTaskNeedWait = true;
            //        //        }
            //        //    }
            //        //}
            //        #endregion
            //        var parts = endCell.group_cell.Split('#');
            //        var num1 = int.Parse(parts[0].Split('-').Last());
            //        var num2 = int.Parse(parts[1].Split('-').Last());
            //        var groupSize = Math.Abs(num2 - num1) + 1;
            //        int low = 0;
            //        if (num2 > num1)
            //        {
            //            low = num1;
            //        }
            //        else
            //        {
            //            low = num2;
            //        }
            //        // 计算索引（0开始）
            //        int index = endCell.f_y - low;
            //        var selfEndCell = 0;
            //        if (index == 2)
            //        {
            //            selfEndCell = 1;
            //        }
            //        else if (index < 2)
            //        {
            //            selfEndCell = (groupSize == 5 ? 4 : 5) - 2 * index;

            //        }
            //        else // index > 2
            //        {
            //            selfEndCell= groupSize == 5 ? 2 * index - 3 : 2 * (index - 2);

            //        }

            //        var anotherEndCell = 0;

            //        int anotherIndex = otherEndCell.f_y - low;

            //        if (anotherIndex == 2)
            //        {
            //            anotherEndCell = 1;
            //        }
            //        else if (anotherIndex < 2)
            //        {
            //            anotherEndCell = (groupSize == 5 ? 4 : 5) - 2 * anotherIndex;

            //        }
            //        else // index > 2
            //        {
            //            anotherEndCell = groupSize == 5 ? 2 * anotherIndex - 3 : 2 * (anotherIndex - 2);

            //        }

            //        if (selfEndCell> anotherEndCell || selfEndCell== anotherEndCell)
            //        {
            //            curTaskNeedWait = true;
            //        }

            //    }

            //    if (curTaskNeedWait == true)
            //    {
            //        // 10是道路  cell_code_wms 输送线这类   double_fork  母轨  还是子轨 1是子轨
            //        if (startCell.cell_code_wms != null && startCell.cell_type == 10 && startCell.double_fork == 1)
            //        {
            //            #region 起点是物流线的入库任务，可以分车，可以取货，不能送货
            //            if (taskOne.status == 3)
            //            {
            //                reMessage = "当前任务终点货位组，存在里侧货位" + otherEndCell.cell_code + "的入库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。当前任务去小黑屋。";

            //            }
            //            #endregion
            //        }
            //        else
            //        {
            //            //起点不是物流线的倒库任务，不能分车
            //            reMessage = "当前任务终点货位组，存在里侧货位" + otherEndCell.cell_code + "的入库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。";
            //        }
            //    }
            //}
            //#endregion

            //#region  2.两个出库任务   不用去小黑屋  等着不取
            ////2.两个出库，当前任务的起点货位是里侧货位，外侧任务未取货，则当前任务不能执行
            //if (otherStartCell.group_cell == startCell.group_cell && startCell.group_cell != null)
            //{
            //    bool curTaskNeedWait = false;
            //    if (otherStartCell.cell_code == startCell.cell_code && startCell.cell_type == 1)
            //    {
            //        reMessage = "两个任务的起点货位相同，无法执行，请人工处理。" + "任务1：" + taskOne.pallet_barcode + ";任务2：" + otherTask.pallet_barcode;
            //        return reMessage;

            //    }
            //    //2.1单进深，y小的是外侧货位
            //    if (startCell.group_cell.Contains("#") == false && startCell.group_cell.Length < 10)
            //    {
            //        //上
            //        if (startCell.ChannelDirection.Equals("U"))
            //        {

            //            if (startCell.f_y < otherStartCell.f_y)
            //            {
            //                //当前出库任务起点是里侧货位，当前任务需要等待
            //                curTaskNeedWait = true;
            //            }

            //        }
            //        else if (startCell.ChannelDirection.Equals("D"))//下
            //        {
            //            if (startCell.f_y > otherStartCell.f_y)
            //            {
            //                //当前出库任务起点是里侧货位，当前任务需要等待
            //                curTaskNeedWait = true;
            //            }
            //        }
            //    }

            //    //2.2双进深  逻辑应该是适配的  可调整的看出库口方向 调整大于小于  可以做配置项 设置 date表 
            //    if (startCell.group_cell.Contains("#") == true && startCell.group_cell.Length > 10)
            //    {
            //        //var IsNearCellBool =  IsNearCell(startCell.cell_code, otherStartCell.cell_code);//,serviceProvider
            //        ////1.是相邻货位   2.出库不是相邻货位 不进行判断
            //        //if (IsNearCellBool == true)
            //        //{
            //        //    //相邻货位  出库任务    想法是 出库点在地图下面  所以按往下走  往下走拐点少
            //        //    //1.先判断当前货位是不是外侧货位  不是外侧货位，存在里侧货位，   当前货位Y小 则不执行  
            //        //    //2.相邻货位  当前货位是里侧货位  另一个任务是外侧货位 当前任务需要等待

            //        //    if (startCell.group_cell.Contains(startCell.cell_code) == false && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == false)
            //        //    {
            //        //        if (startCell.f_y >otherStartCell.f_y)
            //        //        {
            //        //            curTaskNeedWait = true;
            //        //        }
            //        //    }

            //        //    if (startCell.group_cell.Contains(startCell.cell_code) == false && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == true)
            //        //    {
            //        //        curTaskNeedWait = true;

            //        //    }
            //        //}

            //        var parts = startCell.group_cell.Split('#');
            //        var num1 = int.Parse(parts[0].Split('-').Last());
            //        var num2 = int.Parse(parts[1].Split('-').Last());
            //        var result = Math.Abs(num2 - num1) + 1;

            //        int low = 0; 
            //        int[] numbers = new int[result];
            //        if (num2 > num1)
            //        {
            //            low = num1;
            //        }
            //        else
            //        {
            //            low = num2;
            //        }
            //        for (int i = 0; i < result; i++)
            //        {
            //            numbers[i] = low + i; 
            //        }
            //        int index = Array.IndexOf(numbers, startCell.f_y);
            //        int orderSelf = -1;
            //        if (index <=2)
            //        {
            //            int n = index + 1;
            //            orderSelf = 2*n - 1;

            //        }
            //        else
            //        {
            //            int n = index + 1;
            //            orderSelf = 2 * (result - n + 1);
            //        }
            //        int indexAnother = Array.IndexOf(numbers, otherStartCell.f_y);
            //        int orderanother = -1;
            //        if (indexAnother <= 2)
            //        {
            //            int n = indexAnother + 1;
            //            orderanother = 2 * n - 1;

            //        }
            //        else
            //        {
            //            int n = indexAnother + 1;
            //            orderanother = 2 * (result - n + 1);
            //        }
            //        int absoluteDifferenceY = Math.Abs(startCell.f_y - otherStartCell.f_y);
            //        int absoluteDifference = Math.Abs(orderSelf - orderanother);
            //        if (orderSelf > orderanother && (absoluteDifference<=2 && absoluteDifferenceY <=2))
            //        {
            //            curTaskNeedWait = true;
            //        }
            //        if (taskOne.task_kind >=2 && taskOne.status>=1 && otherTask.Rms_no ==0 && curTaskNeedWait)
            //        {
            //            curTaskNeedWait = false;
            //        }
            //    }
            //    if (curTaskNeedWait == true)
            //    {
            //        //出库还需要判断外侧任务是否已取货完成
            //        if (otherTask.status < 3)
            //        {
            //            reMessage = "当前任务起点货位组，存在外侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。请等待。";
            //        }
            //        //小车导航去终点 是已经离开当前货位组的可以执行  没离开的不不能动
            //        if (otherTask.status == 3)
            //        {
            //            //车不在此货位组 
            //            var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
            //            var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
            //           // var otherTaskRmsCell = GetCellFromZXY(otherTaskRms.current_cell);
            //            if (otherTaskRmsCell.group_cell == startCell.group_cell)
            //            {
            //                reMessage = "当前任务起点货位组，存在外侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。外侧货位的四向车未离开货位组。请等待。";
            //            }
            //        }
            //    }
            //}
            //#endregion

            //#region   3.当前任务是入库   另一个是出库   有去小黑屋的
            ////3.当前任务入库，另一个任务出库；
            ////入库 就看终点通道  出库看起点通道
            //if (endCell.group_cell == otherStartCell.group_cell && endCell.group_cell != null)
            //{
            //    bool curTaskNeedWait = false;
            //    if (otherStartCell.cell_code == endCell.cell_code && endCell.cell_type == 1)
            //    {
            //        reMessage = "任务1的终点货位和任务2的起点货位相同，无法执行，请人工处理。" + "任务1：" + taskOne.pallet_barcode + ";任务2：" + otherTask.pallet_barcode;
            //        return reMessage;
            //    }

            //    //1.当前入库  2.其他任务是出库
            //    //3.1单进深  当前入库任务和出库任务是同一个通道  当前入库任务就不能执行   等出库任务执行完事在执行入库
            //    if (endCell.group_cell.Contains("#") == false && endCell.group_cell.Length < 10)
            //    {
            //        //当前入库任务是入库任务，则当前任务需要等待，另一个任务出库取货完成
            //        curTaskNeedWait = true;
            //    }


            //    //3.2双进深
            //    //
            //    if (endCell.group_cell.Contains("#") == true && endCell.group_cell.Length > 10)
            //    {
            //        //是相邻货位
            //        //1.先考虑是不是相邻货位
            //        var IsNearCellBool =  IsNearCell(endCell.cell_code, otherStartCell.cell_code);
                  
            //        if (IsNearCellBool == true)
            //        {
            //            //1.相邻货位  1.1 入库任务如果是外侧货位   当前入库任务不能执行    车比货位大
            //            //2.入库任务不是外侧货位  是不是外侧货位 出库任务都得先执行  限制一个通道只能有一台车
            //            //3.先出的任务是<3 和=3 做判断
            //            curTaskNeedWait = true;
            //        }
            //        else
            //        {
            //            //不是相邻货位  如果都是外侧货位 就互相不限制
            //            //其他的限制一个通道只能进1台车  会有车跑过头 就撞了
            //            if (endCell.group_cell.Contains(endCell.cell_code) == true && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == true)
            //            {
            //                curTaskNeedWait = false;
            //            }
            //            else
            //            {
            //                curTaskNeedWait = true;
            //            }
            //        }
            //    }


            //    if (curTaskNeedWait == true)
            //    {
            //       // if (otherTask.status < 3)
            //       // {

            //            //是道路 并且 子轨
            //            if (startCell.cell_code_wms != null && startCell.cell_type == 10 && startCell.double_fork == 1)
            //            {
            //                #region 起点是物流线的入库任务，可以分车，可以取货，不能送货
            //                // 判断出库的另一个任务 还在当前货位组
            //                if (taskOne.status >= 3)
            //                {
            //                    //另一台出库任务执行到送货动作 
            //                    if (otherTask.status < 3)
            //                    {
            //                        reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
            //                    }
            //                    else
            //                    {
            //                        //判断下另一个车当前位置 是不是还在货位组里
            //                        var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
            //                        var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
            //                        if (otherTaskRmsCell.group_cell == endCell.group_cell)
            //                        {
            //                            reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
            //                        }
            //                    }
                                        
                              
            //                }
            //                #endregion
            //            }
            //            else
            //            {
            //                //起点不是物流线的倒库任务，不能分车   这种不互相堵车  等着就行  入库的堵着的话口急
            //                reMessage = "当前任务终点货位组，存在里侧货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。";

            //            }
            //       // }
                  
            //        //if (otherTask.status == 3)
            //        //{
            //        //    //车不在此货位组  当前车还在当前通道
            //        //    var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
            //        //   // var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
            //        //    var otherTaskRmsCell = GetCellFromZXY(otherTaskRms.current_cell);
            //        //    if (otherTaskRmsCell.group_cell == endCell.group_cell)
            //        //    {
            //        //        reMessage = "当前任务终点货位组，存在里侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。里侧货位的四向车未离开货位组。请等待。";
            //        //    }
            //        //}
            //    }
            //}
            //#endregion

            //#region  4.当前任务出库 另一个任务是入库
            ////4.当前任务出库，另一个任务入库；
            ////当前任务是入库   另一个是出库
            //if (startCell.group_cell == otherEndCell.group_cell && startCell.group_cell != null)
            //{
            //    #region 这种情况不需要判断，只要执行就可以了。

            //    bool curTaskNeedWait = false;
            //    if (otherEndCell.cell_code == startCell.cell_code && endCell.cell_type == 1)
            //    {
            //        reMessage = "任务1的起点和任务2的终点货位相同，无法执行，请人工处理。" + "任务1：" + taskOne.pallet_barcode + ";任务2：" + otherTask.pallet_barcode;
            //        return reMessage;

            //    }
            //    ////4.1单进深
            //    //if (startCell.GroupCode.Contains("#") == false && startCell.GroupCode.Length < 10)
            //    //{

            //    //}
            //    ////4.2双进深
            //    //if (startCell.GroupCode.Contains("#") == true && startCell.GroupCode.Length > 10)
            //    //{
            //    //    //是相邻货位
            //    //    if (IsNearCell(startCell.CellCode, otherEndCell.CellCode) == true)
            //    //    {
            //    //        //三货位组
            //    //        if (RmsInit.GetSameGroupCellCount(startCell) == 3)
            //    //        {

            //    //        }

            //    //        //四货位组
            //    //        if (RmsInit.GetSameGroupCellCount(startCell) == 4)
            //    //        {

            //    //        }
            //    //    }
            //    //}

            //    //if (curTaskNeedWait == true)
            //    //{
            //    //    reMessage = "当前任务终点货位组，其他货位" + otherEndCell.CellCode + "存在出库或倒库任务" + otherTask.PalletBarcode + "未取货。请等待。";

            //    //}
            //    #endregion
            //}
            //#endregion

            ////if (string.IsNullOrEmpty(reMessage) == false)
            ////{
            ////    //判断出的其他任务阻挡当前任务 把优先级提高干
            ////    //如果其他任务阻挡了当前任务，则提高其他任务的优先级
            ////    if (otherTask.status == 0 && otherTask.task_level < 30)
            ////    {
            ////        otherTask.task_level = 30;
            ////        await irmstaskRepository.UpdateAsyncTaskLevel(otherTask);
            ////    }
            ////}
            #endregion
            return reMessage;
        }


        /// <summary>
        /// 选车时候检查两个任务，是否同组货位,返回当前任务taskOne,是否被otherTask阻挡
        /// 存在阻挡返回阻挡的信息，不阻挡返回空字符串
        /// 用来判断任务的顺序
        /// Update KUn  2.0
        /// 目前只支持原点在左上角 和 左下角
        /// 判断是所有任务  不只是没选车的任务   
        /// 升级后这只做选车部分的逻辑判断
        /// </summary>
        /// <param name="taskOne"></param>
        /// <param name="otherTask"></param>
        /// <param name="serviceProvider"></param>
        /// <returns></returns>
        public async Task<string> SelectVehicleCheckTwoTaskABBA(RMSTasks taskOne, RMSTasks otherTask, IServiceProvider serviceProvider)
        {
            #region   容器实例化
            ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            IRmsvehiclesRepository rmsvehiclesRepository = serviceProvider.GetService<IRmsvehiclesRepository>();
            IRMSTaskRepository irmstaskRepository = serviceProvider.GetService<IRMSTaskRepository>();
            #endregion
             
            var reMessage = string.Empty;

            #region   1.1起点终点相同的任务
            //起点和终点均相同，则认为是同一个任务，同一个任务可以执行
            //if (taskOne.Start_cell == otherTask.Start_cell && taskOne.End_Cell == otherTask.End_Cell)
            if ((taskOne.Start_cell, taskOne.End_Cell) == (otherTask.Start_cell, otherTask.End_Cell))
            {
                return reMessage;
            }
            #endregion

            #region   基础货位属性获取  当前任务和其他任务
            var startCell = GetCellFromZXY(taskOne.Start_cell);
            var endCell = GetCellFromZXY(taskOne.End_Cell);
            var otherStartCell = GetCellFromZXY(otherTask.Start_cell);
            var otherEndCell = GetCellFromZXY(otherTask.End_Cell);
            #endregion

            #region  1.两个入库任务   两个任务去同一个通道 里侧的任务没完成  外侧任务不能去送 Update KUn 2.0（入库和移库）  OK

            //这个是取入库任务
            //1.按深度进行判断 单深度 和 双深度
            //2.单深度的  单深 入库任务是同组货位的 里面的先走  
            //if (otherEndCell.group_cell == endCell.group_cell && endCell.group_cell != null)
            if (endCell?.group_cell is { } cellGroup && cellGroup == otherEndCell?.group_cell)
            {
                bool curTaskNeedWait = false;
                bool nextDoorCurTaskNeedWait = false;

                #region    汇总全局WMS下发2终点一样的校验
                if (otherEndCell.cell_code == endCell.cell_code && endCell.cell_type == 1)
                {
                    reMessage = "两个任务的终点货位相同，无法执行，请人工处理。" + "任务1条码：" + taskOne.pallet_barcode + ";任务2条码：" + otherTask.pallet_barcode;
                    return reMessage;

                }
                #endregion

                #region   1.单进深 左上角 和 左下角 原点的写法 ok
                //1.1单进深，y小的是外侧货位 要判断方向  通用写法  适配所有地图
                //在货位表定义的货位组  两侧都能入的定义成双进深的     只有一侧定义成单进深00-00-00
                //if (endCell.group_cell.Contains("#") == false && endCell.group_cell.Length < 10)

                //需要判断当前货位的方向   利用数据库中 GroupDirection 进行判断  方向 ，r=1向右，L=2左，u=4上，d=8下
                if (endCell?.group_cell is { } g && g.Length < 10 && g.IndexOf('#') == -1 )
                {
                    if ( endCell.cell_type == 10 && endCell.double_fork == 1)
                    {
                        //Update KUn 2.0暂时用不上判断  等有特殊场景留用   出库口层间线和提升机组成的通道组，为了车换层判断货位

                    }
                    else
                    {
                        #region  1.判断任务对比 单进深的 里侧货位先选车
                        //Update Kun  优化后  O(1) 写法
                        var curX = endCell.f_x;
                        var curY = endCell.f_y;
                        var tarX = otherEndCell.f_x;
                        var tarY = otherEndCell.f_y;
                        //UD - 原点在左上角
                        //RL - 原点在左下角
                        curTaskNeedWait = endCell.ChannelDirection?.ToUpper() switch
                        {
                            "U" => curY > tarY,
                            "D" => curY < tarY,
                            "R" => curX < tarX,
                            "L" => curX > tarX,
                            _ => false
                        };
                        #endregion

                        #region  2.选车部分隔壁货位组  
                        string strNextDoorCell = string.Empty;
                        //在判断下通道方向隔壁货位是否无货 并且无任务
                        //原点左上角UD
                        //原点左下角RL
                        if (endCell.ChannelDirection?.ToUpper() == "U")
                        {
                            strNextDoorCell = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y - 1:D2}";
                        }
                        else if (endCell.ChannelDirection?.ToUpper() == "D")
                        {
                            strNextDoorCell = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y + 1:D2}";
                        }
                        else if (endCell.ChannelDirection?.ToUpper() == "R")
                        {
                            strNextDoorCell = $"{endCell.f_z:D2}-{endCell.f_x + 1:D2}-{endCell.f_y:D2}";
                        }
                        else if (endCell.ChannelDirection?.ToUpper() == "L")
                        {
                            strNextDoorCell = $"{endCell.f_z:D2}-{endCell.f_x - 1:D2}-{endCell.f_y:D2}";
                        }
                        //首先判断当前货位存在地图中不
                        var cellNextDoorCell = GetCellFromZXY(strNextDoorCell);
                        if (cellNextDoorCell != null)
                        {
                            var isHaveGoodsSingle = await cellCommonRepository.isHaveStockOrNoTask(strNextDoorCell);
                            var executeTaskCountSingle = await irmstaskRepository.taskEndpointsArrHere(strNextDoorCell);
                            if (isHaveGoodsSingle == 0 && executeTaskCountSingle == 0)
                            {
                                nextDoorCurTaskNeedWait = true;
                            }
                        }

                        #endregion

                        #region 老咕噜棒子 注释
                        //if (endCell.ChannelDirection.Equals("U"))
                        //{
                        //    if (endCell.f_y > otherEndCell.f_y)
                        //    {
                        //        //当前入库任务终点是外侧货位，当前任务需要等待
                        //        curTaskNeedWait = true;
                        //    }
                        //}
                        //else if (endCell.ChannelDirection.Equals("D"))
                        //{
                        //    if (endCell.f_y < otherEndCell.f_y)
                        //    {
                        //        //当前入库任务终点是外侧货位，当前任务需要等待
                        //        curTaskNeedWait = true;
                        //    }
                        //}
                        //else if (endCell.ChannelDirection.Equals("R"))
                        //{
                        //    if (endCell.f_x < otherEndCell.f_x)
                        //    {
                        //        curTaskNeedWait = true;
                        //    }

                        //}
                        //else if (endCell.ChannelDirection.Equals("L"))
                        //{
                        //    if (endCell.f_x > otherEndCell.f_x)
                        //    {
                        //        curTaskNeedWait = true;
                        //    }
                        //}
                        #endregion
                    }

                }

                #endregion

                #region 2. 双进深 上下 和 左右两侧都能进入的 OK
                //选车部分逻辑修改优化成适配版本
                //1.先判断 当前货位组 是否有货
                //2.当前货位组无货情况
                //2.1 无货 判断当前谁跟货位组长度均之差值最小 差值小的先选车 OK
                //2.2补充  发送任务时候，发现有深度跟自己一样或者比自己小的 去等待的小黑屋
                //无货 时候  当时有当前货位组的选车的任务，要大于3才能再选
                //3.有货  判断当前任务隔壁位置有没有货，有货的选车
                //4.隔壁货位没货的判断有没有隔壁任务已经执行到送货步骤了，执行到了在选车
                //if (endCell.group_cell.Contains("#") == true && endCell.group_cell.Length > 10)
                //z-x-y
                if (endCell.group_cell is { Length: > 10 } str && !string.IsNullOrWhiteSpace(str) && str.Contains("#"))
                {
                    var curX = endCell.f_x;
                    var curY = endCell.f_y;
                    var tarX = otherEndCell.f_x;
                    var tarY = otherEndCell.f_y;
                    var JudgmentCurValue = 0;
                    var JudgmentOtherValue = 0;

                    var sameStock = await cellCommonRepository.isHaveStockSameGroup(str);
                    //有货 直接判断隔壁  不判断传进来点任务
                    if (sameStock?.Any() == true)
                    {
                        //1.判断有没有隔壁任务已经执行到送货步骤了
                        //2.先判断送货终点隔壁有没有货 没货不选车  这2条件是都不满足
                        //逻辑通过当前终点货位取隔壁货位 
                        string strNextDoorReduce = string.Empty;
                        string strNextDoorAdd = string.Empty;

                        if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            strNextDoorReduce = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y - 1:D2}";
                            strNextDoorAdd = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y + 1:D2}";
                        }
                        else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            strNextDoorReduce = $"{endCell.f_z:D2}-{endCell.f_x - 1:D2}-{endCell.f_y:D2}";
                            strNextDoorAdd = $"{endCell.f_z:D2}-{endCell.f_x + 1:D2}-{endCell.f_y:D2}";
                        }

                        //update KUn 2.0 校验当前货位存在不  并且不是轨道
                        var cellNextDoorCell = GetCellFromZXY(strNextDoorReduce);
                        if (cellNextDoorCell==null||cellNextDoorCell?.cell_type ==10 )
                        {
                            strNextDoorReduce = "-";
                        }
                        var cellstrNextDoorAdd = GetCellFromZXY(strNextDoorAdd);
                        if (cellstrNextDoorAdd == null || cellstrNextDoorAdd?.cell_type == 10)
                        {
                            strNextDoorAdd = "-";
                        }

                        //查询当前隔壁货位都没货
                        var isHaveGoods = await cellCommonRepository.isHaveStockOrNoTask(strNextDoorReduce, strNextDoorAdd);

                        if (isHaveGoods == 0)//&& (strNextDoorAdd !="-" || strNextDoorReduce !="-")
                        {
                            //隔壁货位有没有正在执行，执行步骤大于等于3的  
                            //没有=>不执行
                            var executeTaskCount = await irmstaskRepository.taskEndpointsArrHere(strNextDoorReduce, strNextDoorAdd);
                            if (executeTaskCount == 0)
                            {
                                if (otherEndCell.cell_code == strNextDoorReduce || otherEndCell.cell_code == strNextDoorAdd)
                                {
                                    curTaskNeedWait = true;
                                }
                                else
                                {
                                    nextDoorCurTaskNeedWait = true;
                                }
                            }
                        }
                    }
                    else
                    {
                        #region   1.通道组无货 先比当前任务
                        //无货  判断有无无货但是有任务的
                        var parts = endCell.group_cell.Split('#');
                        var num1 = 0;
                        var num2 = 0;
                        if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            num1 = int.Parse(parts[0].Split('-').Last());
                            num2 = int.Parse(parts[1].Split('-').Last());
                            JudgmentCurValue = curY;
                            JudgmentOtherValue = tarY;
                        }
                        else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            if (parts[0]?.Split('-') is { Length: >= 2 } a1) { int.TryParse(a1[^2], out num1); }
                            if (parts[1]?.Split('-') is { Length: >= 2 } a2) { int.TryParse(a2[^2], out num2); }
                            JudgmentCurValue = curX;
                            JudgmentOtherValue = tarX;
                        }

                        int groupSize = GetNearValueToBorderAvg_OneLine(num1, num2, JudgmentCurValue, JudgmentOtherValue);

                        if (groupSize != JudgmentCurValue)
                        {
                            curTaskNeedWait = true;
                        }
                        #endregion

                        #region  2.选车部分检查隔壁货位
                        //判断下当前货位的隔壁是否有正在执行的没执行到步骤3的任务
                        string strNextDoorReduce = string.Empty;
                        string strNextDoorAdd = string.Empty;

                        if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            strNextDoorReduce = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y - 1:D2}";
                            strNextDoorAdd = $"{endCell.f_z:D2}-{endCell.f_x:D2}-{endCell.f_y + 1:D2}";
                        }
                        else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                        {
                            strNextDoorReduce = $"{endCell.f_z:D2}-{endCell.f_x - 1:D2}-{endCell.f_y:D2}";
                            strNextDoorAdd = $"{endCell.f_z:D2}-{endCell.f_x + 1:D2}-{endCell.f_y:D2}";
                        }
                        var executeTaskCount = await irmstaskRepository.taskEndpointsArrHereUnderThree(strNextDoorReduce, strNextDoorAdd);
                        if (executeTaskCount > 0)
                        {
                            nextDoorCurTaskNeedWait = true;
                        }
                        #endregion
                    }
                }
                #endregion

                #region   校验
                const string MsgTemplate1 = "当前任务终点货位组，存在里侧货位{0}的入库或倒库任务{1}未完成。请等待。";
                const string MsgTemplate2 = "当前任务终点货位组，存在当前货位{0}的里侧货位有执行中任务或者WMS分配空洞。请等待。";
                var cellCode1 = otherEndCell?.cell_code ?? "未知货位";
                var barcode = otherTask?.pallet_barcode ?? "未知条码";
                var cellCode2 = endCell?.cell_code ?? "未知货位";
                if (curTaskNeedWait == true)
                {
                    //reMessage = "当前任务终点货位组，存在里侧货位" + otherEndCell.cell_code + "的入库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。";
                    //reMessage = string.Format(MsgTemplate1, cellCode1, barcode);
                    if (otherTask.task_kind ==1 && taskOne.task_kind ==1)
                    {

                    }
                    else
                    {
                        reMessage = string.Format(MsgTemplate1, cellCode1, barcode);
                    }
                }
                else if (nextDoorCurTaskNeedWait)
                {
                    //reMessage = "当前任务终点货位组，存在里当前货位" + endCell.cell_code + "的里侧货位有执行中任务或者WMS分配空洞。请等待。";
                    reMessage = string.Format(MsgTemplate2, cellCode2);
                }
                #endregion
            }

            #endregion

            #region  2.两个出库任务  不去小黑屋  Update KUn 2.0 (出库和移库)
            //出库WMS必然严格控制顺序 所以不做隔壁货位判断  只判断任务，下错了 路径不通咱也不走

            if (startCell.group_cell is not null && otherStartCell?.group_cell == startCell.group_cell)
            {
                bool curTaskNeedWait = false;

                #region  防御 
                if (otherStartCell.cell_code == startCell.cell_code && startCell.cell_type == 1)
                {
                    reMessage = "两个任务的起点货位相同，无法执行，请人工处理。" + "任务1：" + taskOne.pallet_barcode + ";任务2：" + otherTask.pallet_barcode;
                    return reMessage;

                }
                #endregion

                #region 1.单进深 等外侧执行到步骤3在进行选车   OK
                if (startCell?.group_cell is { Length: < 10 } groupCell && !groupCell.Contains("#"))
                {
                    //上下 左上角原点
                    //左右 左下角原点

                    //不判断邻居货位的原因是 会判断路径通不通，WMS下的有问题的不进行选车

                    #region  老咕噜棒子
                    //1.先判断任务  
                    //if (startCell.ChannelDirection.Equals("U"))
                    //{

                    //    if (startCell.f_y < otherStartCell.f_y)
                    //    {
                    //        //当前出库任务起点是里侧货位，当前任务需要等待
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    //else if (startCell.ChannelDirection.Equals("D"))//下
                    //{
                    //    if (startCell.f_y > otherStartCell.f_y)
                    //    {
                    //        //当前出库任务起点是里侧货位，当前任务需要等待
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    //else if (startCell.ChannelDirection.Equals("R"))//右
                    //{
                    //    if (startCell.f_x > otherStartCell.f_x)
                    //    {
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    //else if (startCell.ChannelDirection.Equals("L"))
                    //{
                    //    if (startCell.f_x < otherStartCell.f_x)
                    //    {
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    #endregion

                    #region  1.判断任务顺序 单进深
                    curTaskNeedWait = startCell.ChannelDirection switch
                    {
                        "U" => startCell.f_y < otherStartCell.f_y,  // 上：y更小则等待
                        "D" => startCell.f_y > otherStartCell.f_y,  // 下：y更大则等待
                        "R" => startCell.f_x > otherStartCell.f_x,  // 右：x更大则等待
                        "L" => startCell.f_x < otherStartCell.f_x,  // 左：x更小则等待
                        _ => false  // 非U/D/R/L方向，默认不等待
                    };
                    #endregion

                }
                #endregion

                #region  2.双进深 ook
                //2.2双进深  逻辑应该是适配的  可调整的看出库口方向 调整大于小于  可以做配置项 设置 date表 
                //if (startCell.group_cell.Contains("#") == true && startCell.group_cell.Length > 10)
                //if (startCell.group_cell is not null && startCell.group_cell.Length > 10 && startCell.group_cell.IndexOf('#') != -1)
                if (startCell.group_cell is { Length: > 10 } s && s.IndexOf('#') != -1)
                {
                    #region   老咕噜棒子
                    //var IsNearCellBool =  IsNearCell(startCell.cell_code, otherStartCell.cell_code);//,serviceProvider
                    ////1.是相邻货位   2.出库不是相邻货位 不进行判断
                    //if (IsNearCellBool == true)
                    //{
                    //    //相邻货位  出库任务    想法是 出库点在地图下面  所以按往下走  往下走拐点少
                    //    //1.先判断当前货位是不是外侧货位  不是外侧货位，存在里侧货位，   当前货位Y小 则不执行  
                    //    //2.相邻货位  当前货位是里侧货位  另一个任务是外侧货位 当前任务需要等待

                    //    if (startCell.group_cell.Contains(startCell.cell_code) == false && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == false)
                    //    {
                    //        if (startCell.f_y >otherStartCell.f_y)
                    //        {
                    //            curTaskNeedWait = true;
                    //        }
                    //    }

                    //    if (startCell.group_cell.Contains(startCell.cell_code) == false && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == true)
                    //    {
                    //        curTaskNeedWait = true;

                    //    }
                    //}
                    #endregion

                    #region  左上角原点  Y 方向判断  左下角原点 X 方向
                    var parts = startCell.group_cell.Split('#');
                    var num1 = 0;
                    var num2 = 0;
                    var result = 0;

                    //原点在左上角 
                    //上下深度
                    if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                    {
                        num1 = int.Parse(parts[0].Split('-').Last());
                        num2 = int.Parse(parts[1].Split('-').Last());
                        result = Math.Abs(num2 - num1) + 1;
                    }
                    else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))//左右深度
                    {

                        if (parts[0]?.Split('-') is { Length: >= 2 } a1) { int.TryParse(a1[^2], out num1); }
                        if (parts[1]?.Split('-') is { Length: >= 2 } a2) { int.TryParse(a2[^2], out num2); }
                        result = Math.Abs(num2 - num1) + 1;
                    }


                    int low = 0;
                    int[] numbers = new int[result];

                    low = Math.Min(num1, num2);
                    for (int i = 0; i < result; i++)
                    {
                        numbers[i] = low + i;
                    }

                    // 拆分奇数货位（正向）、偶数货位（反向）不穿插
                    var oddRacks = numbers.Where(n => n % 2 == 1).OrderBy(n => n).ToList(); // 奇数货位正向
                    var evenRacks = numbers.Where(n => n % 2 == 0).OrderByDescending(n => n).ToList(); // 偶数货位反向

                    Dictionary<int, int> rackToOrderMap = new Dictionary<int, int>();
                    int lastOddOrder = 0;
                    for (int i = 0; i < oddRacks.Count; i++)
                    {
                        int oddOrder = 2 * i + 1;
                        //rackToOrderMap[oddRacks[i]] = oddOrder;
                        rackToOrderMap[numbers[i]] = oddOrder;
                        lastOddOrder = oddOrder;
                    }


                    //偶数 他妈的写麻了 全是这种傻逼逻辑
                    int evenCount = evenRacks.Count;
                    int evenStartOrder = lastOddOrder + 1;
                    int maxValidEvenCount = (evenStartOrder - 2) / 2 + 1;
                    if (evenCount > maxValidEvenCount)
                    {
                        evenStartOrder = 2 * evenCount; // evenCount≥2的偶数
                    }
                    if (evenStartOrder % 2 != 0)
                    {
                        evenStartOrder += 1;
                    }

                    for (int i = 0; i < evenCount; i++)
                    {
                        int evenOrder = evenStartOrder - 2 * i;
                        //rackToOrderMap[evenRacks[i]] = evenOrder;
                        rackToOrderMap[numbers[i+ oddRacks.Count]] = evenOrder;
                    }


                    int index = Array.IndexOf(numbers, startCell.f_y);
                    int orderSelf = index >= 0 && rackToOrderMap.ContainsKey(startCell.f_y) ? rackToOrderMap[startCell.f_y] : -1;

                    int indexAnother = Array.IndexOf(numbers, otherStartCell.f_y);
                    int orderanother = indexAnother >= 0 && rackToOrderMap.ContainsKey(otherStartCell.f_y) ? rackToOrderMap[otherStartCell.f_y] : -1;



                    #region  老咕噜棒子
                    //int index = Array.IndexOf(numbers, startCell.f_y);
                    //int orderSelf = -1;
                    //if (index <= 2)
                    //{
                    //    int n = index + 1;
                    //    orderSelf = 2 * n - 1;

                    //}
                    //else
                    //{
                    //    int n = index + 1;
                    //    orderSelf = 2 * (result - n + 1);
                    //}
                    //int indexAnother = Array.IndexOf(numbers, otherStartCell.f_y);
                    //int orderanother = -1;
                    //if (indexAnother <= 2)
                    //{
                    //    int n = indexAnother + 1;
                    //    orderanother = 2 * n - 1;

                    //}
                    //else
                    //{
                    //    int n = indexAnother + 1;
                    //    orderanother = 2 * (result - n + 1);
                    //}
                    #endregion


                    int absoluteDifferenceY = 0;
                    //int absoluteDifference = Math.Abs(orderSelf - orderanother);
                    if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                    {
                        absoluteDifferenceY = Math.Abs(startCell.f_y - otherStartCell.f_y);
                    }
                    else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                    {
                        absoluteDifferenceY = Math.Abs(startCell.f_x - otherStartCell.f_x);
                    }

                    //相邻的不让走  不相邻能通就选车走就完事
                    if (orderSelf > orderanother && absoluteDifferenceY <= 2&& Math.Abs(index - indexAnother)==1)
                    {
                        curTaskNeedWait = true;
                    }
                    #region
                    //if (orderSelf > orderanother && (absoluteDifference <= 2 && absoluteDifferenceY <= 2))
                    //{
                    //    curTaskNeedWait = true;
                    //}
                    //if (taskOne.task_kind >= 2 && taskOne.status >= 1 && otherTask.Rms_no == 0 && curTaskNeedWait)
                    //{
                    //    curTaskNeedWait = false;
                    //}
                    #endregion
                    #endregion
                }

                #endregion

                #region   校验
                //做判断  这两个出库任务- 执行到送货步骤 就不做顺序限制了   取货之前的步骤限制Update KUn 2.0
                if (curTaskNeedWait == true)
                {

                    const string ReMessageTemplate = "当前任务起点货位组，存在外侧货位{0}的出库或倒库任务{1}未取成。{2}";
                    const string Suffix_Default = "请等待。";
                    const string Suffix_VehicleNotLeave = "外侧货位的四向车未离开货位组。请等待。";
                    var cellCode = otherStartCell?.cell_code ?? "未知货位";
                    var palletBarcode = otherTask?.pallet_barcode ?? "未知条码";

                    //出库还需要判断外侧任务是否已取货完成
                    //1.如果限制当前选车的任务是步骤大于3的就不限制了，执行送货步骤的就是离开的，所以不限制别人
                    //Update KUn 2.0
                    if (otherTask.status < 3)
                    //if (otherTask.status > 0 && otherTask.status < 3)
                    {
                        //reMessage = "当前任务起点货位组，存在外侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。请等待。";

                        reMessage = string.Format(ReMessageTemplate, cellCode, palletBarcode, Suffix_Default);
                    }

                    //小车导航去终点 是已经离开当前货位组的可以执行  没离开的不不能动
                    //车已经不在当前货位组了，就可以执行选车了，不能等后续任务都完成
                    //Update KUn 2.0
                    if (otherTask.status == 3)
                    {
                        //车不在此货位组 
                        var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                        //var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
                        var otherTaskRmsCell = GetCellFromZXY(otherTaskRms.current_cell);
                        if (otherTaskRmsCell.group_cell == startCell.group_cell)
                        {
                            ////reMessage = "当前任务起点货位组，存在外侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。外侧货位的四向车未离开货位组。请等待。";

                            //reMessage = string.Format(ReMessageTemplate, cellCode, palletBarcode, Suffix_VehicleNotLeave);
                            var thisTaskRms = await rmsvehiclesRepository.GetRmsVehicle(taskOne.Rms_no);
                            var thisTaskRmsCell = GetCellFromZXY(thisTaskRms.current_cell);
                            if (thisTaskRmsCell.group_cell == startCell.group_cell)
                            {
                                reMessage = string.Format(ReMessageTemplate, cellCode, palletBarcode, Suffix_VehicleNotLeave);
                            }
                        }
                    }
                }
                #endregion
            }
            #endregion

            #region    3.当前任务是入库   另一个是出库   有去   小黑屋    小黑屋是个骚东西
            //3.当前任务入库，另一个任务出库；
            //入库 就看终点通道  出库看起点通道
            //if (endCell.group_cell == otherStartCell.group_cell && endCell.group_cell != null)
            if (endCell?.group_cell is { } group && group == otherStartCell?.group_cell)
            {
                bool curTaskNeedWait = false;

                #region 防御性编程 入库终点  不能 是出库的起点  校验WMS下发的任务
                if (otherStartCell.cell_code == endCell.cell_code && endCell.cell_type == 1)
                {
                    //reMessage = "当前入库任务的终点货位和出库任务的起点货位相同，无法执行，请人工处理。" + "入库任务1：" + taskOne.pallet_barcode + ";出库任务任务2：" + otherTask.pallet_barcode;

                    reMessage = string.Format(
                        "当前入库任务的终点货位和出库任务的起点货位相同，无法执行，请人工处理。入库任务1：%s; 出库任务2：%s",
                        taskOne.pallet_barcode,
                        otherTask.pallet_barcode
                    );
                    return reMessage;
                }
                #endregion

                #region   单进深
                //1.单进深 有出库任务的通道入库任务等待
                //1.当前入库  2.其他任务是出库
                //3.1单进深  当前入库任务和出库任务是同一个通道  当前入库任务就不能执行   等出库任务执行完事在执行入库

                //3.1 当前入库  另一个出库  这种入库等待
                if ( endCell.group_cell.Length < 10 && endCell.group_cell.Contains("#") == false)
                {
                    //当前入库任务是入库任务，则当前任务需要等待，另一个任务出库取货完成
                    curTaskNeedWait = true;
                }

                #endregion

                #region    双进深
                //3.2双进深
                if (endCell.group_cell.Length > 10 && endCell.group_cell.Contains("#") == true)
                {


                    //判断是不是相邻货位  Update KUn 2.0 增加了X 方向，以前只有Y方向
                    var IsNearCellBool = false;

                    if ("UD,U,D".Contains(endCell.ChannelDirection?.ToUpper()))
                    {

                        IsNearCellBool = IsNearCell(endCell.cell_code, otherStartCell.cell_code);//,serviceProvider
                    }
                    else if ("R,L".Contains(endCell.ChannelDirection?.ToUpper()))
                    {
                        IsNearCellBool = IsNearCellToX(endCell.cell_code, otherStartCell.cell_code);
                    }

                    //1.相邻货位  1.1 入库任务如果是外侧货位   当前入库任务不能执行    车比货位大
                    //2.入库任务不是外侧货位  是不是外侧货位 出库任务都得先执行  限制一个通道只能有一台车
                    //3.先出的任务是<3 和=3 做判断

                    //3.2 相邻的肯定不能走  但是相邻的如果步骤是3了并且出库
                    if (IsNearCellBool == true)
                    {
                        curTaskNeedWait = true;
                    }
                    #region 注释
                    //不相邻的 我决定让他2人就往里干撞不了就是了
                    //else
                    //{
                    //    //不相邻的货位  都是外侧货位就不限制了   Update KUn 2.0 
                    //    //
                    //    //不是相邻货位  如果都是外侧货位 就互相不限制
                    //    //其他的限制一个通道只能进1台车  会有车跑过头 就撞了
                    //    if (endCell.group_cell.Contains(endCell.cell_code) == true && otherStartCell.group_cell.Contains(otherStartCell.cell_code) == true)
                    //    {
                    //        curTaskNeedWait = false;
                    //    }
                    //    else
                    //    {
                    //        curTaskNeedWait = true;
                    //    }
                    //}
                    #endregion
                }

                if (curTaskNeedWait == true)
                {

                    #region  区分是子轨还是不是子轨  Update KUn 2.0
                    //是道路 并且 子轨
                    if (startCell.cell_code_wms != null && startCell.cell_type == 10 && startCell.double_fork == 1)
                    {
                        #region 起点是物流线的入库任务，可以分车，可以取货，不能送货
                        // 判断出库的另一个任务 还在当前货位组
                        if (taskOne.status >= 3)
                        {
                            //另一台出库任务执行到送货动作 
                            if (otherTask.status < 3)
                            {
                                reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
                            }
                            else
                            {
                                //判断下另一个车当前位置 是不是还在货位组里
                                var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                                var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
                                if (otherTaskRmsCell.group_cell == endCell.group_cell)
                                {
                                    reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
                                }
                            }
                        }
                        #endregion
                    }
                    else
                    {
                        //起点不是物流线的倒库任务，不能分车   这种不互相堵车  等着就行  移库的堵着的话口急
                        reMessage = "当前任务终点货位组，存在里侧货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。";

                    }
                    #endregion

                    #region  注释
                    // if (otherTask.status < 3)
                    // {

                    //#region  区分是子轨还是不是子轨 
                    ////是道路 并且 子轨
                    //if (startCell.cell_code_wms != null && startCell.cell_type == 10 && startCell.double_fork == 1)
                    //{
                    //    #region 起点是物流线的入库任务，可以分车，可以取货，不能送货
                    //    // 判断出库的另一个任务 还在当前货位组
                    //    if (taskOne.status >= 3)
                    //    {
                    //        //另一台出库任务执行到送货动作 
                    //        if (otherTask.status < 3)
                    //        {
                    //            reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
                    //        }
                    //        else
                    //        {
                    //            //判断下另一个车当前位置 是不是还在货位组里
                    //            var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                    //            var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
                    //            if (otherTaskRmsCell.group_cell == endCell.group_cell)
                    //            {
                    //                reMessage = "当前任务终点货位组，其他货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未取货。请等待。当前任务去小黑屋。";
                    //            }
                    //        }
                    //    }
                    //    #endregion
                    //}
                    //else
                    //{
                    //    //起点不是物流线的倒库任务，不能分车   这种不互相堵车  等着就行  移库的堵着的话口急
                    //    reMessage = "当前任务终点货位组，存在里侧货位" + otherStartCell.cell_code + "存在出库或倒库任务" + otherTask.pallet_barcode + "未完成。请等待。";

                    //}
                    //#endregion

                    // }

                    //if (otherTask.status == 3)
                    //{
                    //    //车不在此货位组  当前车还在当前通道
                    //    var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                    //   // var otherTaskRmsCell = await cellCommonRepository.GetCellFromZXY(otherTaskRms.current_cell);
                    //    var otherTaskRmsCell = GetCellFromZXY(otherTaskRms.current_cell);
                    //    if (otherTaskRmsCell.group_cell == endCell.group_cell)
                    //    {
                    //        reMessage = "当前任务终点货位组，存在里侧货位" + otherStartCell.cell_code + "的出库或倒库任务" + otherTask.pallet_barcode + "未取成。里侧货位的四向车未离开货位组。请等待。";
                    //    }
                    //}

                    #endregion
                }
                #endregion
            }
            #endregion

            #region  4.当前任务出库 另一个任务是入库 Update KUn2.0
            //4.当前任务出库，另一个任务入库；
            //当前任务是入库   另一个是出库
            if (startCell.group_cell != null && startCell.group_cell == otherEndCell.group_cell )
            {
                #region 这种情况不需要判断，只要执行就可以了。
                //bool curTaskNeedWait = false;
                if (otherEndCell.cell_code == startCell.cell_code && endCell.cell_type == 1)
                {
                    reMessage = "任务1的起点和任务2的终点货位相同，无法执行，请人工处理。" + "任务1：" + taskOne.pallet_barcode + ";任务2：" + otherTask.pallet_barcode;
                    return reMessage;
                }
                #region  注释
                ////4.1单进深
                //if (startCell.GroupCode.Contains("#") == false && startCell.GroupCode.Length < 10)
                //{

                //}
                ////4.2双进深
                //if (startCell.GroupCode.Contains("#") == true && startCell.GroupCode.Length > 10)
                //{
                //    //是相邻货位
                //    if (IsNearCell(startCell.CellCode, otherEndCell.CellCode) == true)
                //    {
                //        //三货位组
                //        if (RmsInit.GetSameGroupCellCount(startCell) == 3)
                //        {

                //        }

                //        //四货位组
                //        if (RmsInit.GetSameGroupCellCount(startCell) == 4)
                //        {

                //        }
                //    }
                //}

                //if (curTaskNeedWait == true)
                //{
                //    reMessage = "当前任务终点货位组，其他货位" + otherEndCell.CellCode + "存在出库或倒库任务" + otherTask.PalletBarcode + "未取货。请等待。";

                //}
                #endregion
                #endregion
            }
            #endregion

            #region  5.提升优先级  选车优先级的，不是执行的  选车优先级提升至 30 Update KUn 2.0
            if (string.IsNullOrEmpty(reMessage) == false)
            {
                //Update KUn 2.0 判断出的其他任务阻挡当前任务 把优先级提高干 如果其他任务阻挡了当前任务，则提高其他任务的优先级
                if (otherTask.status == 0 && otherTask.task_level < 30)
                {
                    otherTask.task_level = 30;
                    await irmstaskRepository.UpdateAsyncTaskLevel(otherTask);
                }
            }
            #endregion

            return reMessage;
        }

        /// <summary>
        /// 计算两个整数的平均值，返回离平均值更近的数；距离相等则返回较小值
        /// Update KUn 2.0
        /// </summary>
        /// <param name="num1">第一个数</param>
        /// <param name="num2">第二个数</param>
        /// <returns>符合规则的目标值</returns>
        private int GetNearValueToBorderAvg_OneLine(int a, int b, int x, int y) =>
            Math.Abs(x - (a + b) / 2.0) < Math.Abs(y - (a + b) / 2.0) ? x : Math.Abs(y - (a + b) / 2.0) < Math.Abs(x - (a + b) / 2.0) ? y : Math.Min(x, y);
        /// <summary>
        /// 返回task的同货位的其他货位限制原因  大任务的起点 终点   
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>

        public async Task<string> CheckCurRmsTaskABBARmsTask(RMSTasks task, IServiceProvider serviceProvider)
        {
            #region    1.取出货位信息
            ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            IRMSTaskRepository irmstaskRepository = serviceProvider.GetService<IRMSTaskRepository>();
            IRmsvehiclesRepository rmsvehiclesRepository = serviceProvider.GetService<IRmsvehiclesRepository>();
            //起点货位信息
            var startCell = await cellCommonRepository.GetCellFromZXY(task.Start_cell);
            //终点货位信息
            var endCell = await cellCommonRepository.GetCellFromZXY(task.End_Cell);

            StringBuilder sb = new();
            #endregion

            #region 2.检查起点货位组的其他任务
            var startGroupCellCode = GetGroupCellCodeExceptSelf(startCell);
            //判断同组货位是不是空
            if (string.IsNullOrEmpty(startGroupCellCode) == false)
            {
                //var rmsTask = await irmstaskRepository.GetDevices();
                ////查出任务列表中起点或者终点是当前货位组的所有任务  （查出当前任务的 货位组的所有任务）
                //var startGroupHaveOtherTask = rmsTask.AsQueryable()
                //    .Where(a => startGroupCellCode.Contains(a.Start_cell) || startGroupCellCode.Contains(a.End_Cell)).ToList();

                //同组货位除了自己的所有任务 （起点是同组货位和终点是同组货位的所有任务）
                //var startGroupHaveOtherTask = await irmstaskRepository.GetAllTaskSameGroup(startGroupCellCode);
                var startGroupHaveOtherTask = await irmstaskRepository.GetAllTaskSameGroupExceptSelf(startGroupCellCode, task);

                if (startGroupHaveOtherTask != null && startGroupHaveOtherTask.Count > 0)
                {
                    foreach (var otherTask in startGroupHaveOtherTask)
                    {
                        //起点货位组所有任务，依次和当前检测的任务做判断
                        var re = await CheckTwoTaskABBA(task, otherTask, serviceProvider);
                        if (string.IsNullOrEmpty(re) == false)
                        {
                            sb.Append(re).Append(";");
                        }

                        #region 入库选车 一个通道一个车
                        //新增同一通道一台车限制
                        //判断起点是不是货位组  是货位的进这个选车处理   出库和移库的 选车的时候不能选

                        if (startCell.cell_type == 1 && otherTask.task_kind > 1 && task.status == 0)
                        {
                            var reMessage = string.Empty;
                            if (otherTask.status == 3)
                            {
                                if (otherTask.Rms_Id != 0)
                                {
                                    //判断当前车的位置
                                    var verchile = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_Id);
                                    if (verchile != null)
                                    {
                                        if (startGroupCellCode.Contains(verchile.current_cell) || verchile.current_cell == startCell.cell_code)
                                        {
                                            reMessage = "当前通道存在车辆，请等待" + otherTask.Rms_Id.ToString();
                                        }
                                    }
                                }
                            }
                            else
                            {
                                //必须是选车了 更新
                                if (otherTask.Rms_Id != 0)
                                {
                                    reMessage = "当前通道正有一台车在工作，请等待";
                                }
                            }
                            if (string.IsNullOrEmpty(reMessage) == false)
                            {
                                sb.Append(reMessage).Append(";");
                                string result = sb.ToString().TrimEnd(';') + ";";
                                sb.Clear();
                                sb.Append(result);
                            }
                        }
                        #endregion
                    }
                }

            }
            #endregion

            #region  3.检查终点货位组的其他任务  当前终点货位组
            var endGroupCellCode = GetGroupCellCodeExceptSelf(endCell);

            if (string.IsNullOrEmpty(endGroupCellCode) == false)
            {
                //var rmsTask = await irmstaskRepository.GetDevices();
                //var endGroupHaveOtherTask = rmsTask.AsQueryable()
                //    .Where(a => endGroupCellCode.Contains(a.Start_cell) || endGroupCellCode.Contains(a.End_Cell)).ToList();
                //var endGroupHaveOtherTask = await irmstaskRepository.GetAllTaskSameGroup(endGroupCellCode);
                var endGroupHaveOtherTask = await irmstaskRepository.GetAllTaskSameGroupExceptSelf(endGroupCellCode, task);
                if (endGroupHaveOtherTask != null && endGroupHaveOtherTask.Count > 0)
                {
                    foreach (var otherTask in endGroupHaveOtherTask)
                    {
                        //终点货位组所有任务，依次和当前检测的任务做判断
                        var re = await CheckTwoTaskABBA(task, otherTask, serviceProvider);
                        if (string.IsNullOrEmpty(re) == false)
                        {
                            sb.Append(re).Append(";");
                        }
                    }
                }
            }
            #endregion

            #region     4.返回值
            if (sb.Length > 0)
            {
                return sb.ToString();
            }
            else
            {
                return string.Empty;
            }
            #endregion
        }

        /// <summary>
        /// 选车时的排序规则  
        /// 判断通道先后执行顺序开始选车执行
        /// Update Kun 2.0 OOk
        /// </summary>
        /// <param name="task"></param>
        /// <param name="serviceProvider"></param>
        /// <returns></returns>
        public async Task<string> SelectCheckCurRmsTaskABBARmsTask(RMSTasks task, IServiceProvider serviceProvider)
        {
            #region     1.从服务容器中取出实现类 Update KUn 2.0
            ICellCommonRepository cellCommonRepository = serviceProvider.GetService<ICellCommonRepository>();
            IRMSTaskRepository irmstaskRepository = serviceProvider.GetService<IRMSTaskRepository>();
            IRmsvehiclesRepository rmsvehiclesRepository = serviceProvider.GetService<IRmsvehiclesRepository>();
            var startCell = await cellCommonRepository.GetCellFromZXY(task.Start_cell);     //起点货位信息
            var endCell = await cellCommonRepository.GetCellFromZXY(task.End_Cell); //终点货位信息
            StringBuilder sb = new();
            #endregion

            #region 2.检查起点货位组的其他任务 Update KUn 2.0
            var startGroupCellCode = GetGroupCellCodeExceptSelf(startCell);
            if (!string.IsNullOrWhiteSpace(startGroupCellCode))
            {
                #region 
                //var rmsTask = await irmstaskRepository.GetDevices();
                ////查出任务列表中起点或者终点是当前货位组的所有任务  （查出当前任务的 货位组的所有任务）
                //var startGroupHaveOtherTask = rmsTask.AsQueryable()
                //    .Where(a => startGroupCellCode.Contains(a.Start_cell) || startGroupCellCode.Contains(a.End_Cell)).ToList();
                #endregion

                //同组货位除了自己的所有任务 （起点是同组货位和终点是同组货位的所有任务）
                //var startGroupHaveOtherTask = await irmstaskRepository.GetAllTaskSameGroup(startGroupCellCode);
                var startGroupHaveOtherTask = await irmstaskRepository.GetAllTaskSameGroupExceptSelf(startGroupCellCode, task);
                //if (startGroupHaveOtherTask != null && startGroupHaveOtherTask.Count > 0)
                if (startGroupHaveOtherTask?.Any() == true)
                {
                    foreach (var otherTask in startGroupHaveOtherTask)
                    {
                        //起点货位组所有任务，依次和当前检测的任务做判断
                        var re = await SelectVehicleCheckTwoTaskABBA(task, otherTask, serviceProvider);
                        if (string.IsNullOrEmpty(re) == false)
                        {
                            sb.Append(re).Append(";");
                        }
                        #region   大于入库任务的所有任务  起点校验 起点货位组  起点货位组有车不能选车 Update KUn 2.0  选车部分特殊逻辑

                        //Update KUn  一个通道最多2台车限制
                        //选车时候 任务类型是移库 和 出库的 起点是货位的
                        //1.校验其他任务是到 当前货位组的  不管是步骤1 和3 的 路线    判断步骤 1 和  3 通道锁定的路线 
                        //2.校验当前任务选车 是去起点的  包含在当前上一步骤的1，3路线中不,步骤1的不让选，去起点的不让多车，3的只要车动了不在当前位置了就行，不用不在当前通道
                        //3.只有双深货位组坐这个进多车的逻辑   单深的不判断  一个通道只能1台车干活
                        //4.当前任务的终点 是不是当前通道  或者 不是当亲通道


                        //Update KUn 2.0  起点是货位  移库或者出库任务  没选车的
                        //除了入库任务的  出库任务可以进两台车   
                        if ((startCell.cell_type == 1 || startCell.cell_type == 3) && otherTask.task_kind > 1 && task.status == 0)
                        {
                            var reMessage = string.Empty;

                            //判断跟他比对的任务是不是占用着当前通道呢
                            if (otherTask.status == 3)
                            {
                                if (otherTask.Rms_Id != 0)
                                {
                                    var otherEndCell = await cellCommonRepository.GetCellFromZXY(otherTask.End_Cell);
                                    var otherEndGroupCellCode = GetGroupCellCodeExceptSelf(otherEndCell);
                                    if (startGroupCellCode?.Contains(otherEndGroupCellCode) == true)
                                    {
                                        //取出当前车表 对应的车的信息
                                        var verchile = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_Id);
                                        if (verchile != null)
                                        {
                                            if (startGroupCellCode?.Contains(verchile.current_cell) == true || verchile.current_cell == startCell.cell_code)
                                            {
                                                reMessage = "当前通道存在车辆，请等待" + otherTask.Rms_Id.ToString();
                                            }
                                        }
                                    }
                                    else
                                    {
                                        //Update KUn 2.0 
                                        //判断当前车取货货位组 是否被 otherTask 占用，没占用  就不管了
                                        var otherTaskRms = await rmsvehiclesRepository.GetRmsVehicle(otherTask.Rms_no);
                                        var otherTaskRmsCell = GetCellFromZXY(otherTaskRms.current_cell);
                                        if (otherTaskRmsCell.group_cell == startCell.group_cell)
                                        {
                                            reMessage = "有正在向当前通道执行的车，请等待" + otherTask.Rms_Id.ToString();
                                        }

                                        //reMessage = "有正在向当前通道执行的车，请等待" + otherTask.Rms_Id.ToString();
                                    }
                                }
                            }
                            else if (otherTask.status <=2)
                            {
                                if (otherTask.Rms_Id != 0)
                                {
                                    reMessage = "当前通道正有一台车在工作，请等待";
                                }
                            }
                            if (string.IsNullOrEmpty(reMessage) == false)
                            {
                                sb.Append(reMessage).Append(";");
                                string result = sb.ToString().TrimEnd(';') + ";";
                                sb.Clear();
                                sb.Append(result);
                            }
                        }
                        #endregion
                    }
                }
            }
            #endregion

            #region  3.检查终点货位组的其他任务  当前终点货位组 Update KUn 2.0
            var endGroupCellCode = GetGroupCellCodeExceptSelf(endCell);

            //if (string.IsNullOrEmpty(endGroupCellCode) == false)
            if (string.IsNullOrWhiteSpace(endGroupCellCode) == false)
            {
                //var endGroupHaveOtherTask = await irmstaskRepository.GetAllTaskSameGroup(endGroupCellCode);
                var endGroupHaveOtherTask = await irmstaskRepository.GetAllTaskSameGroupExceptSelf(endGroupCellCode, task);

                //if (endGroupHaveOtherTask != null && endGroupHaveOtherTask.Count > 0)
                if (endGroupHaveOtherTask?.Any() == true)
                {
                    foreach (var otherTask in endGroupHaveOtherTask)
                    {
                        //终点货位组所有任务，依次和当前检测的任务做判断
                        var re = await SelectVehicleCheckTwoTaskABBA(task, otherTask, serviceProvider);
                        if (string.IsNullOrEmpty(re) == false)
                        {
                            sb.Append(re).Append(";");
                        }
                    }
                }
            }
            #endregion

            #region     4.返回值
            if (sb.Length > 0)
            {
                return sb.ToString();
            }
            else
            {
                return string.Empty;
            }
            #endregion
        }




        /// <summary>
        /// 获取当前RMS任务类型的 task_kind
        /// 1 入库
        /// 2.出库
        /// 3.移库 
        /// 4.倒库
        /// </summary>
        /// <param name="task"></param>
        /// <returns></returns>
        public int GetRmsTaskKind(RMSTasks task)
        {
            if (task.task_kind == null)
            {
                return 0;
            }
            else
            {
                return Convert.ToInt32(task.task_kind);
            }
        }


        /// <summary>
        /// 更新WMS任务列表的设备状态  发10是车当前取起点取货了
        /// </summary>
        /// <param name="task"></param>
        /// <param name="status"></param>
        /// <returns></returns>
        /// 


        //public async Task<bool> statusfeedbackTask(WCSTASK task, int status,IServiceProvider serviceProvider)
        //{
        //    IWCSTaskRepository wCSTaskRepository = serviceProvider.GetService<IWCSTaskRepository>();
        //    var re = await wCSTaskRepository.updateWMSFlag(task, status);
        //    if (re  == true)
        //    {
        //        return true;
        //    }else 
        //    {
        //        return false;
            
        //    }
        //}



        private static object _queryTaskNo = new object();
        private static readonly SemaphoreSlim GetRmsTaskNoLock = new SemaphoreSlim(1, 1);
        /// <summary>
        /// 生成RMS大任务任务号 Kevin
        /// </summary>
        /// <returns></returns>
        public async Task<int> GetRmsTaskNo(IServiceProvider serviceProvider)
        {
            await GetRmsTaskNoLock.WaitAsync();
            try
            {
                IDictDataRepRepository dictDataRepRepository = serviceProvider.GetService<IDictDataRepRepository>();
                var dictData = await dictDataRepRepository.GetDictionaryValue("RMS任务号");
                int newValue = -1;
                //var dictData = _dictDataRep.AsQueryable().Where(a => a.code == "RMS任务号").First();
                if (dictData != null)
                {
                    var re = int.TryParse(dictData, out newValue);
                    if (re == true)
                    {
                        newValue++;
                        if (newValue >= 59000)
                        {
                            newValue = 30000;
                        }
                    }
                    else
                    {
                        newValue = 30000;
                    }
                }
                else
                {
                    //插入一条字典
                    newValue = 30000;
                }

                //判断WCSTASK表是否有重复值
                if (await IFExitRmsTaskNo(newValue, serviceProvider) == true)
                {
                    await UpdateRmsTaskNo(newValue, serviceProvider);
                    newValue = await GetRmsTaskNo(serviceProvider);

                }

                await UpdateRmsTaskNo(newValue, serviceProvider);

                return newValue;
            }
            catch (Exception ex)
            {
                string Message = ex.Message + ex.StackTrace;
                _logger.LogInformation("GetRmsTaskNo****异常****" + Message);
                return -1;
            }
            finally
            {
                GetRmsTaskNoLock.Release();
            }
        }



        /// <summary>
        /// 判断RMS任务号在队列中是否存在，true已经存在；false不存在
        /// </summary>
        /// <param name="rmsTaskNo"></param>
        /// <returns></returns>
        public async Task<bool> IFExitRmsTaskNo(int rmsTaskNo,IServiceProvider serviceProvider)
        {
            try
            {
                IRMSTaskRepository irmstaskRepository = serviceProvider.GetService<IRMSTaskRepository>();
                var count =await irmstaskRepository.GetRMSTaskNoAlreadyExist(rmsTaskNo);
                if (count.Count() > 0)
                {
                    return true;
                }
                else
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation("IFExitRmsTaskNo*****异常:"+ ex.Message);
                return false;
            }
            finally
            {

            }
        }

        /// <summary>
        /// 获取当前发送小任务的下一条任务
        /// </summary>
        /// <param name="instr"></param>
        /// <returns></returns>
        public async Task<Rms_instructions> GetNextInstr(Rms_instructions instr,IServiceProvider serviceProvider)
        {
            IRmsInstructionsRepository rmsInstructionsRepository = serviceProvider.GetService<IRmsInstructionsRepository>();
            var _rmsInstructionsRep =await  rmsInstructionsRepository.GetRMSInstructions();
            if (_rmsInstructionsRep == null) return null;
            var next = _rmsInstructionsRep.Where(a => a.task_no == instr.task_no && a.instructions_no > instr.instructions_no).OrderBy(a => a.instructions_no).FirstOrDefault();


                if (next != null)
                {
                    return next;
                }
           
            return null;
        }
        /// <summary>
        /// 任务号重复更新任务号码
        /// </summary>
        /// <param name="rmsTaskNo"></param>
        /// <returns></returns>
        public async Task<bool> UpdateRmsTaskNo(int rmsTaskNo, IServiceProvider serviceProvider)
        {
            try
            {
                IDictDataRepRepository dictDataRepRepository = serviceProvider.GetService<IDictDataRepRepository>();
                var count =await dictDataRepRepository.UpdateAsyncDictDataValueRMSNo(rmsTaskNo);
                if (count > 0)
                {
                    return true;
                }
                else
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
               
                _logger.LogInformation("UpdateRmsTaskNo****任务号重复****:" +ex.Message);
               return false;
            }
        }
        /// <summary>
        /// 获取当前货位组的同组货位  通过初始化内存获取 基本数据   不能用它获取时时数据
        /// </summary>
        /// <param name="cell"></param>
        /// <returns></returns>
        public  List<WCSCELL> GetGroupCell(WCSCELL cell)
        {
            var endSameGroup = allCell.Where(a => a.group_cell == cell.group_cell);
            if (endSameGroup.Any())
            {
                return endSameGroup.ToList();
            }
            else
            {
                return new List<WCSCELL>();
            }
        }


    }
}
