using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using static Kean.Domain.Device.Commands.AutoGenerateCommand;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 抽象四向车驱动
    /// </summary>
    public abstract class FourWayVehicleAbstractDriver : IDriver
    {
        public struct CreateMessage
        {
            public int TaskNo;
            public string PalletBarcode;
            public int TaskKind;
            public KeyValuePair<string, string> Original;
            public KeyValuePair<string, string> Destination;
            public int relControlID;
            public string startGroup;
            public int priority;
        }

        public struct SendRCSTaskMessage
        {
            public int startFlag;
            public int taskNo;
            public int CommandType;
            public int TaskID;
            public int TaskIDSend;
            public int FromDevice;
            public int FromBay;
            public int FromRow;
            public int FromTier;
            public int ToDevice;
            public int ToBay;
            public int ToRow;
            public int ToTier;
            public string PalletID;
            public int Point_Count;
            public int[] Offset;
            public int MaxSpeed;
            public int MaxAcc;
            public int MaxDcc;
            public int CTN_Weight;
            public int intRmsNo;
            public string strStartCellSend;
            public string strEndCellSend;
            public string intStartCell_code_rmsSend;
            public int strStartindexSend;
            public string intEndCell_Code_rmsSend;
            public string strEndindexSend;
            public bool ifNeedReversing;
            public int intCurDirectionValue;
            public int intifEdge;
            public int intDevice_command_index;
            public int startIsMu;
            public int endIsMu;
            public int intxSeerStar;
            public int intySeerStar;
            public int intxSeerEnd;
            public int intySeerEnd;
            public int intDoorOpen;
        }

        private static ConcurrentDictionary<string, IDictionary<string, Models.WCSDEVICE>> _stations = new(); // 接驳站台

        protected readonly IServiceProvider _serviceProvider; // 服务供应商
        protected readonly ILogger<AutoReceiveCommandHandler> _logger;
        /*
         * 初始化 Kean.Domain.Device.Drivers.StackerAbstractDriver 类的新实例
         */
        public FourWayVehicleAbstractDriver(IServiceProvider serviceProvider, ILogger<AutoReceiveCommandHandler> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.GenerateInstructions 方法
         */
        public virtual Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.Device> device, KeyValuePair<string, Models.Device> forward)
        {
           throw new NotImplementedException();
        }




        /// <summary>
        /// Kevin  四向车拆分任务方法
        /// 需要插入的所有字段统计
        /// 正式有效驱动 
        /// </summary>
        /// <param name="device"></param>
        /// <param name="forward"></param>
        /// <param name="data"></param>
        /// <returns></returns>
        public virtual Task<Instruction[]> GenerateInstructions(KeyValuePair<string, Models.WCSDEVICE> device, KeyValuePair<string, Models.WCSDEVICE> forward,object data)
        {
            var instructions = new List<Instruction>();
            if (data is CreateMessage message)
            {
                instructions.Add(new Instruction
                {
                    //1.大任务号
                    Task = message.TaskNo,
                    //2.任务条码
                    Barcode = message.PalletBarcode,
                    //3.任务优先级
                    Priority = message.priority,
                    //4.循环小序号  拆分的小任务  没有唯一序号   只有发送的时候更新唯一小任务号  for循环整
                   //5.指令类型  四向车大任务是 99  只包含起点终点
                    Type = InstructionType.LanewayVirtual,
                    //6.大任务起点  key 寸的是货位  没有货位存的就是当前站台号
                    Original = message.Original.Key,
                    //7.起点设备 货位 就是laney 对应的值
                    OriginalDevice = device.Value.DeviceId.ToString(),
                    //8.下发任务起点的排列层 Z-X—Y  
                    OriginalCoordinate = device.Key,
                    //9.大任务终点
                    Destination = message.Destination.Key,
                    //10.终点设备
                    DestinationDevice = forward.Value.DeviceId.ToString(),
                    //11.终点 Z—X-Y
                    DestinationCoordinate = forward.Key,
                    //四项车号写死了
                    deviceIndex =1099,
                    Command =0,
                    sendCount=0,
                    currentLocation="-"


                });

            }
         
            //货位校验
            return Task.FromResult(instructions.ToArray());
        }






        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.EncodeOutput 方法
         * 四向车订阅解析 协议
         * 
         */
        public virtual Task<byte[]> EncodeOutput(Models.Device device, Instruction instruction, InstructionHeader header)
        {
            if (instruction == null)
            {
                return Task.FromResult(new byte[20] { (byte)header, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            }
            else
            {
                var number = BitConverter.GetBytes((ushort)instruction.Number);
                var regex = new Regex("^\\d{2}-\\d{2}-\\d{2}$");
                var originalCoordinate = regex.IsMatch(instruction.OriginalCoordinate) ? instruction.OriginalCoordinate.Split('-') : new string[] { "0", "0", "0" };
                var destinationCoordinate = regex.IsMatch(instruction.DestinationCoordinate) ? instruction.DestinationCoordinate.Split('-') : new string[] { "0", "0", "0" };
                var coordinateOffset = device.Parameter.Value<string>("coordOffset").Split(',');
                return Task.FromResult(new byte[]
                {
                    /* 00 标志位 */ (byte)header,
                    /* 01 指令   */ (byte)((int)instruction.Type % 10),
                    /* 02 指令号 */ number[1],
                    /* 03 指令号 */ number[0],
                    /* 04 取货 X */ (byte)(int.Parse(originalCoordinate[1]) + int.Parse(coordinateOffset[1])),
                    /* 05 取货 Y */ (byte)(int.Parse(originalCoordinate[2]) + int.Parse(coordinateOffset[2])),
                    /* 06 取货 Z */ (byte)(int.Parse(originalCoordinate[0]) + int.Parse(coordinateOffset[0])),
                    /* 07 送货 X */ (byte)(int.Parse(destinationCoordinate[1]) + int.Parse(coordinateOffset[1])),
                    /* 08 送货 Y */ (byte)(int.Parse(destinationCoordinate[2]) + int.Parse(coordinateOffset[2])),
                    /* 09 送货 Z */ (byte)(int.Parse(destinationCoordinate[0]) + int.Parse(coordinateOffset[0])),
                    /* 10 备用   */ 0,
                    /* 11 备用   */ 0,
                    /* 12 备用   */ 0,
                    /* 13 备用   */ 0,
                    /* 14 备用   */ 0,
                    /* 15 备用   */ 0,
                    /* 16 备用   */ 0,
                    /* 17 备用   */ 0,
                    /* 18 备用   */ 0,
                    /* 19 备用   */ 0
                });
            }
        }




        /// <summary>
        /// 四向车发送任务协议  协议转换部分     转 转转  顺风顺水 事事如意
        /// </summary>
        /// <param name="device"></param>
        /// <param name="Data"></param>
        /// <returns></returns>
        public virtual Task<byte[]> EncodeOutput(int device, object Data)
        {
            //four-way Vehical
            if (Data == null)
            {
                var result = new byte[110];
                return Task.FromResult(result);
            }
            else
            {
                if (Data is SendRCSTaskMessage message)
                {

                    #region 为了适配协议转换类型部分
                    //心跳  门
                    //UInt16 Heart = 1;
                    UInt16 Heart = (ushort)message.intDoorOpen;



                    //CommandID  命令序列号  小任务号
                    UInt16 CommandID =(ushort) message.TaskIDSend;
                    //CommandType  命令类型 
                    UInt16 CommandType = (ushort) message.CommandType;
                    //TaskID 任务序列号 大任务号   taskNo
                    UInt16 TaskID = (ushort) message.TaskID;
                    //FromDevice 起点设备 无效设备
                    UInt16 FromDevice  = (ushort) message.FromDevice;
                    //FromBay 起点列号
                    UInt16 FromBay = (ushort) message.FromBay;
                    //FromRow 起点排号 
                    UInt16 FromRow = (ushort) message.FromRow;
                    //FromTier 起点层号
                    UInt16 FromTier = (ushort) message.FromTier;
                    //ToDevice 终点设备
                    UInt16 ToDevice = (ushort) message.ToDevice;
                    //ToBay 终点列号
                    UInt16 ToBay = (ushort) message.ToBay;
                    //ToRow 终点排号
                    UInt16 ToRow = (ushort) message.ToRow;
                    //ToTier 终点层号
                    UInt16 ToTier = (ushort) message.ToTier;
                    //PalletID 托盘号   转成2个字节写过去 封装个转换Uint类型的写法
                    //Char[20] PalletID = message.PalletID;
                   // char[] PalletID = message.PalletID.PadRight(20, '0').ToCharArray(); 
                    char[] PalletID = (message.PalletID ?? "").PadRight(20, string.IsNullOrEmpty(message.PalletID) ? '\0' : '0').Substring(0, 20).ToCharArray();
                    //Start_Bay_LOC  起始列坐标 当前的  偏移量   直接填值 （需要求和的值）
                    int Start_Bay_LOC =   message.intxSeerStar;
                    //Start_ROW_LOC 起点排坐标  偏移量
                    int Start_ROW_LOC = message.intySeerStar;
                    //End_Bay_LOC 目标点列坐标
                    int End_Bay_LOC =  message.intxSeerEnd;
                    //End_ROW_LOC 目标点排坐标 
                    int End_ROW_LOC = message.intySeerEnd;
                    //Point_Count 经过的货格数
                    UInt16 Point_Count = (ushort)message.Point_Count;
                    //Offset 排或者列方向的坐标偏移量数组 相邻货格的间距（相对值） 绝对值 （就是每个的间距） 表中的间距
                    //传值可以是负数 都行
                    //ushort[] Offset = message.Offset.AsParallel() 
                    //    .Select(x => x < 0 ? Math.Abs(x) > ushort.MaxValue ? ushort.MaxValue : (ushort)Math.Abs(x)
                    //                                                      : x > ushort.MaxValue ? ushort.MaxValue : (ushort)x).ToArray();
                    ushort[] Offset = (message.Offset?.AsParallel()
                       .Select(x => x < 0 ? Math.Abs(x) > ushort.MaxValue? ushort.MaxValue: (ushort)Math.Abs(x)
                                                                          : x > ushort.MaxValue ? ushort.MaxValue: (ushort)x) .ToArray()) ?? new ushort[] { 0 };


                    //  UInt16[] Offset = message.Offset;
                    //MaxSpeed  无 最大车速
                    UInt16 MaxSpeed = (ushort)message.MaxSpeed;
                    //MaxAcc 最大加速度
                    UInt16 MaxAcc = (ushort)message.MaxAcc;
                    //MaxDcc 最大减速度
                    UInt16 MaxDcc = (ushort)message.MaxDcc;
                    //CTN_Weight  货物重量
                    UInt16 CTN_Weight = (ushort)message.CTN_Weight;
                    #endregion
                    #region 正式转换部分  
                    //Win 系统 BitConverter  是小端 
                    //if (BitConverter.IsLittleEndian)
                    //{
                    //    Array.Reverse(bytes);
                    //}

                  


                    var HeartNumber = BitConverter.GetBytes(Heart);
                    //转换成字节 命令字
                    var CommandIDNumber = BitConverter.GetBytes(CommandID);
                    //命令类型 CommandType 2字节
                    var CommandTypeNumber = BitConverter.GetBytes(CommandType);
                    //任务序列号 TaskID 大任务号
                    var TaskIDNumber  = BitConverter.GetBytes(TaskID);
                    //FromDevice 起点设备
                    var FromDevicenumber = BitConverter.GetBytes(FromDevice);
                    //FromBay 起点列号
                    var FromBayNumber = BitConverter.GetBytes(FromBay);
                    //FromRow 起点排号
                    var FromRowNumber = BitConverter.GetBytes(FromRow);
                    //FromTier 起点层号
                    var FromTierNumber = BitConverter.GetBytes(FromTier);
                    //ToDevice 终点设备
                    var ToDevicenumber = BitConverter.GetBytes(ToDevice);
                    //ToBay 终点列号
                    var ToBayNumber = BitConverter.GetBytes(ToBay);
                    //ToRow 终点排号
                    var ToRowNumber = BitConverter.GetBytes(ToRow);
                    //ToTier 终点层号
                    var ToTierNumber = BitConverter.GetBytes(ToTier);
                    //PalletID 托盘号  char 对应电气就是字节倒叙写就行
                    //Start_Bay_LOC 起始列坐标
                    var Start_Bay_LOCNumber = BitConverter.GetBytes(Start_Bay_LOC);
                    //Start_ROW_LOC 起点排坐标
                    var Start_ROW_LOCNumber =BitConverter.GetBytes(Start_ROW_LOC);
                    //End_Bay_LOC 目标点列坐标
                    var End_Bay_LOCNumber = BitConverter.GetBytes(End_Bay_LOC);
                    //End_ROW_LOC 目标点排坐标
                    var End_ROW_LOCNumber = BitConverter.GetBytes(End_ROW_LOC);
                    //Point_Count 经过的货格数
                    var Point_CountNumber = BitConverter.GetBytes(Point_Count);
                    //Offset 排或者列方向的坐标偏移量数组  40个字节 一个数占 2字节
                    //小端  [0x34, 0x12, 0x78, 0x56]    不行用Array.Reverse(ushortBytes);
                    //返回结果是大端
                //    byte[] Offsetbytes = new byte[Offset.Length * 2]; // 每个 ushort 占 2 字节
                    byte[] Offsetbytes = new byte[40]; // 每个 ushort 占 2 字节
                    for (int i = 0; i < Offset.Length; i++)
                    {
                        byte[] ushortBytes = BitConverter.GetBytes(Offset[i]);
                        if (BitConverter.IsLittleEndian) // 若系统为小端序，反转字节
                        {
                            Array.Reverse(ushortBytes);  // 结果（大端序）：[12 34 56 78]
                        }
                        Array.Copy(ushortBytes, 0, Offsetbytes, i * 2, 2);
                    }
                    //MaxSpeed 最大车速
                    var MaxSpeedNumber = BitConverter.GetBytes(MaxSpeed);
                    //MaxAcc 最大加速度
                    var MaxAccNumber = BitConverter.GetBytes(MaxAcc);
                    //MaxDcc 最大减速度
                    var MaxDccnumber = BitConverter.GetBytes(MaxDcc);
                    //CTN_Weight 货物重量
                    var CTN_WeightNumber = BitConverter.GetBytes(CTN_Weight);



                    #endregion

                    try
                    {
                        #region  记录四向车发送日志部分
                        var logData = new Dictionary<string, object>
                        {
                            // 基本命令信息
                            ["Heart"] = (ushort)1,
                            ["CommandID"] = (ushort)message.TaskIDSend,
                            ["CommandType"] = (ushort)message.CommandType,
                            ["TaskID"] = (ushort)message.TaskID,

                            // 起点信息
                            ["FromDevice"] = (ushort)message.FromDevice,
                            ["FromBay"] = (ushort)message.FromBay,
                            ["FromRow"] = (ushort)message.FromRow,
                            ["FromTier"] = (ushort)message.FromTier,

                            // 终点信息
                            ["ToDevice"] = (ushort)message.ToDevice,
                            ["ToBay"] = (ushort)message.ToBay,
                            ["ToRow"] = (ushort)message.ToRow,
                            ["ToTier"] = (ushort)message.ToTier,

                            // 托盘信息
                            ["PalletID"] = message.PalletID.PadRight(20, '0').ToCharArray(),

                            // 坐标信息
                            ["Start_Bay_LOC"] = message.intxSeerStar,
                            ["Start_ROW_LOC"] = message.intySeerStar,
                            ["End_Bay_LOC"] = message.intxSeerEnd,
                            ["End_ROW_LOC"] = message.intySeerEnd,

                            // 路径信息
                            ["Point_Count"] = (ushort)message.Point_Count,
                            ["Offset"] = (message.Offset?.AsParallel()
                                           .Select(x => x < 0 ?
                                               Math.Abs(x) > ushort.MaxValue ? ushort.MaxValue : (ushort)Math.Abs(x) :
                                               x > ushort.MaxValue ? ushort.MaxValue : (ushort)x)
                                           .ToArray()) ?? new ushort[] { 0 },

                            // 运动参数
                            ["MaxSpeed"] = (ushort)message.MaxSpeed,
                            ["MaxAcc"] = (ushort)message.MaxAcc,
                            ["MaxDcc"] = (ushort)message.MaxDcc,
                            ["CTN_Weight"] = (ushort)message.CTN_Weight
                        };
                        var messageLog = JsonSerializer.Serialize(logData, new JsonSerializerOptions
                        {
                            WriteIndented = true
                        });
                        // IDictDataRepRepository dictDataRepRepository = _serviceProvider.GetService <> ();

                        //增加个发送任务his表 设备号  任务号  发送的任务JSON  发送的时间 
                        _logger.LogInformation(1, "四向车发送日志*****车号****" + device.ToString() + "****报文****" + messageLog);


                        #endregion
                    }
                    catch (Exception ex)
                    {

                        _logger.LogInformation(1, "四向车发送日志*****异常****" + device.ToString() + "****报文****" + ex.StackTrace);
                    }
                   





                    return Task.FromResult(new byte[]
                        {
                             /*转换是小端模式(小端  低字节存于低地址，高字节存于高地址 [0x34, 0x12])右往左*/
                             /*写给电气是大端模式(大端 ） 从左往右写的*/
                             
                             /*心跳 */  HeartNumber[1],
                             /*心跳  */  HeartNumber[0],


                             /*CommandID  命令序列号  */  CommandIDNumber[1],
                             /*CommandID  命令序列号  */  CommandIDNumber[0],
                             /* CommandType  命令类型 */  CommandTypeNumber[1],
                             /* CommandType  命令类型 */  CommandTypeNumber[0],
                             /* TaskID   任务序列号 */    TaskIDNumber[1],
                             /* TaskID   任务序列号 */    TaskIDNumber[0],
                             /* FromDevice  起点设备 */   FromDevicenumber[1],
                             /* FromDevice  起点设备 */   FromDevicenumber[0],
                             /* FromBay  起点列号 */      FromBayNumber[1],
                             /* FromBay  起点列号 */      FromBayNumber[0],
                             /* FromRow 起点排号 */       FromRowNumber[1],
                             /* FromRow 起点排号 */       FromRowNumber[0],
                             /* FromTier 起点层号 */      FromTierNumber[1],
                             /* FromTier 起点层号 */      FromTierNumber[0],
                             /* ToDevice 终点设备 */      ToDevicenumber[1],
                             /* ToDevice 终点设备 */      ToDevicenumber[0],
                             /* ToBay 终点列号 */         ToBayNumber[1],
                             /* ToBay 终点列号 */         ToBayNumber[0],
                             /* ToRow 终点排号 */         ToRowNumber[1],
                             /* ToRow 终点排号 */         ToRowNumber[0],
                             /* ToTier  终点层号 */       ToTierNumber[1],
                             /* ToTier  终点层号 */       ToTierNumber[0],
                             /* PalletID 托盘号 */       (byte) PalletID[0],
                             /* PalletID 托盘号 */       (byte) PalletID[1],
                             /* PalletID 托盘号 */       (byte) PalletID[2],
                             /* PalletID 托盘号 */       (byte) PalletID[3],
                             /* PalletID 托盘号 */       (byte) PalletID[4],
                             /* PalletID 托盘号 */       (byte) PalletID[5],
                             /* PalletID 托盘号 */       (byte) PalletID[6],
                             /* PalletID 托盘号 */       (byte) PalletID[7],
                             /* PalletID 托盘号 */       (byte) PalletID[8],
                             /* PalletID 托盘号 */       (byte) PalletID[9],
                             /* PalletID 托盘号 */       (byte) PalletID[10],
                             /* PalletID 托盘号 */       (byte) PalletID[11],
                             /* PalletID 托盘号 */       (byte) PalletID[12],
                             /* PalletID 托盘号 */       (byte) PalletID[13],
                             /* PalletID 托盘号 */       (byte) PalletID[14],
                             /* PalletID 托盘号 */       (byte) PalletID[15],
                             /* PalletID 托盘号 */       (byte) PalletID[16],
                             /* PalletID 托盘号 */       (byte) PalletID[17],
                             /* PalletID 托盘号 */       (byte) PalletID[18],
                             /* PalletID 托盘号 */       (byte) PalletID[19],
                             /* Start_Bay_LOC 起始列坐标 bytes = [0x34, 0x12, 0x78, 0x56] */
                             /* Start_Bay_LOC 起始列坐标 */Start_Bay_LOCNumber[3],
                             /* Start_Bay_LOC 起始列坐标 */Start_Bay_LOCNumber[2],
                             /* Start_Bay_LOC 起始列坐标  */Start_Bay_LOCNumber[1],
                             /* Start_Bay_LOC 起始列坐标  */Start_Bay_LOCNumber[0],
                             /* Start_ROW_LOC 起点排坐标 */Start_ROW_LOCNumber[3],
                             /* Start_ROW_LOC 起点排坐标 */Start_ROW_LOCNumber[2],
                             /* Start_ROW_LOC 起点排坐标 */Start_ROW_LOCNumber[1],
                             /* Start_ROW_LOC 起点排坐标 */Start_ROW_LOCNumber[0],
                             /* End_Bay_LOC 目标点列坐标 */End_Bay_LOCNumber[3],
                             /* End_Bay_LOC 目标点列坐标 */End_Bay_LOCNumber[2],
                             /* End_Bay_LOC 目标点列坐标 */End_Bay_LOCNumber[1],
                             /* End_Bay_LOC 目标点列坐标 */End_Bay_LOCNumber[0],
                             /* End_ROW_LOC 目标点排坐标 */End_ROW_LOCNumber[3],
                             /* End_ROW_LOC 目标点排坐标 */End_ROW_LOCNumber[2],
                             /* End_ROW_LOC 目标点排坐标 */End_ROW_LOCNumber[1],
                             /* End_ROW_LOC 目标点排坐标 */End_ROW_LOCNumber[0],
                             /* Point_Count 经过的货格数 */Point_CountNumber[1],
                             /* Point_Count 经过的货格数 */Point_CountNumber[0],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[0],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[1],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[2],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[3],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[4],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[5],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[6],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[7],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[8],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[9],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[10],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[11],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[12],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[13],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[14],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[15],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[16],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[17],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[18],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[19],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[20],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[21],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[22],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[23],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[24],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[25],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[26],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[27],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[28],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[29],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[30],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[31],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[32],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[33],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[34],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[35],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[36],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[37],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[38],
                             /* Offset 排或者列方向的坐标偏移量数组 */ Offsetbytes[39],
                             /* MaxSpeed 最大车速 */                   MaxSpeedNumber[1],
                             /* MaxSpeed 最大车速 */                   MaxSpeedNumber[0],
                             /* MaxAcc  最大加速度 */                  MaxAccNumber[1],
                             /* MaxAcc  最大加速度 */                  MaxAccNumber[0],
                             /* MaxDcc 最大减速度 */                   MaxDccnumber[1],
                             /* MaxDcc 最大减速度 */                   MaxDccnumber[0],
                             /* CTN_Weight  货物重量 */                CTN_WeightNumber[1],
                             /* CTN_Weight  货物重量 */                CTN_WeightNumber[0],

                        });


                }
                else
                {
                    //传入参数有问题的傻吊
                    var result = new byte[110];
                    return Task.FromResult(result);
                }

            }
        }



        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.DecodeInput 方法
         * Kevin 四向车订阅驱动   对应的是世仓给的协议
         * DB553   默认理解我按照 大端方式读取  opc Ua 默认大端序
         * 
         * 
         * 
         * 
         */
        public virtual Task<Data> DecodeInput(Models.WCSDEVICE device, byte[] data)
        {
            if (data.Length < 20)
            {
                return Task.FromResult<Data>(null);
            }
            byte[] speedConversion = new byte[4] { data[34], data[35], data[36], data[37] };
            Array.Reverse(speedConversion);
            byte[] TotalMileage = new byte[4] { data[76], data[77], data[78], data[79] };
            Array.Reverse(TotalMileage);
            byte[] TotalRunTime = new byte[4] { data[80], data[81], data[82], data[83] };
            Array.Reverse(TotalRunTime);




            // 原始的64位值计算
            long longValue = ((long)data[46] << 56) + ((long)data[47] << 48) +
                             ((long)data[48] << 40) + ((long)data[49] << 32) +
                             ((long)data[50] << 24) + ((long)data[51] << 16) +
                             ((long)data[52] << 8) + data[53];

            //int intValueSafe = BitConverter.ToInt32(BitConverter.GetBytes(longValue), 0);
            ////报警码的解析
            //int faultCode1 = (data[46] << 24) + (data[47] << 16) + (data[48] << 8) + data[49];
            //int faultCode2 = (data[50] << 24) + (data[51] << 16) + (data[52] << 8) + data[53];
            ////faultCode1  是 DBW46  1~32 对应表里不同的报警
            ////faultCode2  是 DBW50 1~32 对应表里不同的报警
            List<int> bytes = new List<int>();
            //for (int i = 1; i <= 64; i++)
            //{
            //    int shift = i;
            //    // 位掩码
            //    long mask = 1L << shift;
            //    if ((longValue & mask) ==mask)
            //    {
            //        bytes.Add(i+1);
            //    } 

            //}
            for (int i = 32; i < 64; i++)
            {
                long mask = 1L << i;
                if ((longValue & mask) != 0)
                {
                    bytes.Add(i - 31);  // 转换为1~32的编号
                }
            }

            // 检查后32位 (DBW50 - 对应33~64)
            for (int i = 0; i < 32; i++)
            {
                long mask = 1L << i;
                if ((longValue & mask) != 0)
                {
                    bytes.Add(i + 33);  // 转换为33~64的编号
                }
            }



            //int[] bits2 = new int[33];
            ////faultCode1  是 DBW46  1~32 对应表里不同的报警
            ////faultCode2  是 DBW50 1~32 对应表里不同的报警
            //for (int k = 1; k <= 32; k++)
            //{
            //    int shift = k;
            //    // 位掩码
            //    int mask = 1 << shift;
            //    // 判断当前位是1还是0
            //    //  int bitValue = (faultCode1 & mask) != 0 ? 1 : 0;
            //    bits2[k] = (faultCode2 & mask) != 0 ? 1 : 0;
            //}






            var raw = new JObject
            {

                /* 00 心跳   */                     ["HeartBeat"] = (data[0]<< 8) + data[1],
                /* 01 心跳   */
                /* 02 指令序号 小任务 */            ["CommandID"] = (data[2]<< 8) + data[3],
                /* 03 指令序号 小任务 */      
                /* 04 命令类型   */                 //["instruction"] = BitConverter.ToInt16([data[3], data[2]]),
                /* 05 命令类型   */                 ["instruction"] = (data[4]<< 8) + data[5],
                /* 06 当前命令状态   */           
                /* 07 当前命令状态   */             ["CommandState"] = (data[6]<< 8) + data[7],   
                /* 08 缓存命令序列号   */               
                /* 09 缓存命令序列号   */           ["BufCommandID"] = (data[8]<< 8) + data[9],   
                /* 10 缓存命令状态   */             
                /* 11 缓存命令状态   */             ["BufCommandState"] = (data[10]<< 8) + data[11],   
                /* 12 当前任务序列号   */                
                /* 13 当前任务序列号   */           ["TaskID"] = (data[12]<< 8) + data[13],   
                /* 14 任务标志   */            
                /* 15 任务标志   */                 ["TaskFlag"] = (data[14]<< 8) + data[15], 
                /* 16 当前列号  */                  
                /* 17 当前列号  */                  ["Bay"] = (data[16]<< 8) + data[17],
                /* 18 当前排号  */              
                /* 19 当前排号  */                  ["Row"] = (data[18]<< 8) + data[19],          
                /* 20 当前层号  */              
                /* 21 当前层号  */                  ["Tier"] = (data[20]<< 8) + data[21],   
                /* 22-24 车高中低位 24到28都没用  */["HighStatus"] = (data[22]<< 8) + data[23], 
                /* 30 电池电量  */              
                /* 31 电池电量  */                  ["BatteryStatus"] = (data[30]<< 8) + data[31],
                /* 32 托盘状态  */                  ["PalletState"] = (data[32] & 1)== 1 ? 1 : 0,
                /* 32 控制模式  */                  ["ControlMode"] = (data[32] & 2)== 2 ? 1 : 0,
                /* 32 工作状态  */                  ["FaultState"] = (data[32] & 4)== 4 ? 1 : 0,
                /* 32 急停状态  */                  
                /* 32 运动状态  */                  ["MotionStatus"] = (data[32] & 16)== 16 ? 1 : 0,
                /* 32 低电量  */                    ["LowBattery"] = (data[32] & 32)== 32 ? 1 : 0,
                /* 32 充电状态 0未冲 1冲 */         ["ChargeStatus"] = (data[32] & 64)== 64 ? 1 : 0,
                /* 32 X运动方向 0y,1X  */           ["TowardX"] = (data[32] & 128)== 128 ? 1 : 0,
                /* 33 满电状态  */                  ["FullBattery"] = (data[33] & 1)== 1 ? 1 : 0,
                /* 34 移动速度  */                  ["CallBackStatus"] = (data[33] & 4)== 4 ? 1 : 0,
                /* 35 移动速度  */                  
                /* 36 移动速度  */                  
                /* 37 移动速度  */                  ["Speed"] = BitConverter.ToSingle(speedConversion,0),
                /* 38-45没用 useless  */
                /* 46 故障码  */                    
                /* 47 故障码  */  
                /* 48 故障码  */
                /* 49 故障码  */                    ["FaultCode1"] = (data[46] << 24) + (data[47] << 16) +(data[48] << 8) + data[49],
                /* 50 故障码  */                   
                /* 51 故障码  */                   
                /* 52 故障码  */                   
                /* 53 故障码  */                    ["FaultCode2"] = (data[50] << 24) + (data[51] << 16) + (data[52] << 8)+  data[53],
                /* 54 托盘号  */
                /* 55 托盘号  */
                /* 56 托盘号  */
                /* 57 托盘号  */
                /* 58 托盘号  */
                /* 59 托盘号  */
                /* 60 托盘号  */
                /* 61 托盘号  */
                /* 62 托盘号  */
                /* 63 托盘号  */
                /* 64 托盘号  */
                /* 65 托盘号  */
                /* 66 托盘号  */
                /* 67 托盘号  */
                /* 68 托盘号  */
                /* 69 托盘号  */
                /* 70 托盘号  */
                /* 71 托盘号  */
                /* 72 托盘号  */
                /* 73 托盘号  */                   ["barcode"] = Encoding.ASCII.GetString(data, 54, 20),
                /* 74 货物重量  */
                /* 75 货物重量  */
                /* 76 累计行驶里程  */
                /* 77 累计行驶里程  */
                /* 78 累计行驶里程  */
                /* 79 累计行驶里程  */             ["TotalMileage"] = BitConverter.ToSingle(TotalMileage, 0),
                /* 80 累计运行时间  */
                /* 81 累计运行时间  */
                /* 82 累计运行时间  */
                /* 83 累计运行时间  */             ["TotalRunTime"] = BitConverter.ToSingle(TotalRunTime, 0),
                /* 报警代码合并 */
                /* 报警代码合并 把2个Dint类型合并成一个  */ ["FaultCodeTotal"] = ((long)data[46] << 56) | ((long)data[47] << 48) | ((long)data[48] << 40 )| ((long)data[49] << 32)| ((long)data[50] << 24)| ((long)data[51] << 16)| ((long)data[52] << 8)| data[53],

                                                    ["ErrorList"] = string.Join(";", bytes),

            };
            #region
            //int state = 0;
            //int intStateM = (data[32] & 16) == 16 ? 1 : 0;
            //if (intStateM ==1)
            //{
            //    state = 1;
            //}

            //int intStateF = (data[32] & 4) == 4 ? 1 : 0;
            //if (intStateF == 1) 
            //{

            //    state = 0;
            //}
            //else
            //{
            //    state = 30;
            //}

            //int intStateC = (data[32] & 2) == 2 ? 1 : 0;
            //if (intStateC == 1)
            //{
            //    state = 0;
            //}
            //else
            //{
            //    state = 30;
            //}
            #endregion
            //运动状态
            int intStateM = (data[32] & 16) != 0 ? 1 : 0;
            //工作状态  报警还是空闲
            int intStateF = (data[32] & 4) != 0 ? 1 : 0;
            //手动自动
            int intStateC = (data[32] & 2) != 0 ? 1 : 0;

            var charging = (data[32] & 64) == 64 ? 1 : 0;
            var ControlMode = (data[32] & 2) == 2 ? 1 : 0;
            int state =0;
            if (intStateM == 1)
            {
                state = 1;
            }
            else if (charging == 1)
            {
                //充电中
                state = 9;
            }
            else if (ControlMode ==0)
            {
                //Update KUn 3.0
                state = 10;
            }
            else if (intStateF == 1 || intStateC == 1)
            {
                state = 0;
            }


            if (intStateF ==0)
            {
                state = 30;
            }

            var firstNonZero = bytes.FirstOrDefault(b => b != 0);
            long faultUp = firstNonZero != 0 ? firstNonZero : 0;


           // data[1] switch { 0 => DeviceState.Idle, 1 => DeviceState.Running, 2 => DeviceState.Finished, _ => DeviceState.Error },

            return Task.FromResult(new Data
            {
                Raw = raw,
                Loaded = (data[32] & 1)== 1 ? 1 : 0 ,
                // ["state"] = state switch { 0 => nameof(DeviceState.Idle), 1 => nameof(DeviceState.Running), 2 => nameof(DeviceState.Finished), _ => nameof(DeviceState.Error) },
                State = state switch { 0 => DeviceState.Idle, 1 => DeviceState.Running, 2 => DeviceState.Finished, 9 => DeviceState.Charging, 10 => DeviceState.Hand, _ => DeviceState.Error },
                Error = faultUp,
                //Instruction = (data[12] << 8) + data[13]
                Instruction = (data[2] << 8) + data[3]
                //Instruction = BitConverter.ToInt16([data[12], data[13]]),
                //["instruction"] = (data[12] << 8) + data[13]
                //["ack"] = new byte[20] 
            });
        }

        public Task<bool> SendingInstruction(Models.Device device, Instruction[] instructions, int index)
        {
            return Task.FromResult(true);
        }

        public Task<Data> DecodeInput(Models.Device device, byte[] data)
        {
            throw new NotImplementedException();
        }
    }
}
