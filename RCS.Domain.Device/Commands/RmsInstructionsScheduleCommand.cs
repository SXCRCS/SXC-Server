using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 四向车 RMS 大任务处理
    /// </summary>
    public class RmsInstructionsScheduleCommand : ICommand
    {
        /// <summary>
        /// 命令参数
        /// </summary>
        [Output]
        public JObject Parameter { get; private set; }

        /// <summary>
        /// 下一条命令
        /// </summary>
        [Output]
        public AutoCompleteCommand Next { get; private set; }

        //public string OneLayerChukuCellCode = "01-01-20";
        //public string TwoLayerChukuCellCode = "02-01-20";
        //public string ThreeLayerChukuCellCode = "03-01-20";
        //public string FourLayerChukuCellCode = "04-01-20";

        /// <summary>
        /// 发送消息的结构体   业务和协议分离
        /// </summary>
        public struct SendRCSTaskMessage
        {
            public int startFlag;        //开始标志
            public int taskNo;       //任务号  大任务号
            public int CommandType;   //命令类型
            public int TaskID;         //命令序列号
            public int TaskIDSend;         //发送命令序列号
            public int FromDevice;     //起点设备
            public int FromBay;        //起点列号 
            public int FromRow;        //起点排号
            public int FromTier;        //起点层号
            public int ToDevice;        //终点设备
            public int ToBay;        //终点列号
            public int ToRow;        //终点排号
            public int ToTier;        //终点层号
            public string PalletID;        //托盘号
            public int Point_Count;        //经过的货格数
            public int[]  Offset;        //排或者列方向的坐标偏移量数组
            public int MaxSpeed;        //最大车速
            public int MaxAcc;        //最大加速度
            public int MaxDcc;        //最大减速度
            public int CTN_Weight;        //最大减速度  int
            public int intRmsNo;        //当前车号 int
            public string strStartCellSend;        //起点货位 int
            public string strEndCellSend;        //终点货位 int
            public string intStartCell_code_rmsSend;        //起点对应的rms货位
            public int strStartindexSend;        //起点对应的设备号
            public string intEndCell_Code_rmsSend;        //终点对应的rms货位
            public string strEndindexSend;        //终点对应的rms货位
            public bool ifNeedReversing;        //第一条是不是需要换向
            public int intCurDirectionValue;        //当前任务朝向取值
            public int intifEdge;        //1是边缘 0不是边缘
            public int intDevice_command_index;        //设备命令
            public int startIsMu;        //起点母轨   子轨 1 母轨是2
            public int endIsMu;        //终点是母轨   子轨 1 母轨是2
            public int intxSeerStar;   //起点X偏移量  给的距离的和
            public int intySeerStar;    //Y
            public int intxSeerEnd;    //终点X
            public int intySeerEnd;    //终点Y
            public int intDoorOpen;    //是否开门

        };






    }

}

