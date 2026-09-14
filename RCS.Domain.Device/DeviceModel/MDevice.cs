using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 初始化加载内存状态的表
    /// </summary>
    public class MDevice
    {
        int _devindex;
        /// <summary>
        /// 设备唯一索引
        /// </summary>
        public int DeviceIndex
        {
            get { return _devindex; }
            set { _devindex = value; }
        }

        int _devindexNo;
        /// <summary>
        /// 设备编码  预留的多写一个
        /// </summary>
        public int DeviceIndexNo
        {
            get { return _devindexNo; }
            set { _devindexNo = value; }
        }


        int _deviceKind;
        /// <summary>
        /// 设备类型索引
        /// </summary>
        public int DeviceKind
        {
            get { return _deviceKind; }
            set { _deviceKind = value; }
        }



        int _dbw1address;
        /// <summary>
        /// DB1区的发送数据的起始地址
        /// </summary>
        public int Dbw1Address
        {
            get { return _dbw1address; }
            set { _dbw1address = value; }
        }



        int _dbw1SendLength;
        /// <summary>
        /// DB1区的发送长度
        /// </summary>
        public int Dbw1SendLength
        {
            get { return _dbw1SendLength; }
            set { _dbw1SendLength = value; }
        }



        int _dbw2address;
        /// <summary>
        /// DB2区的获取数据的起始地址
        /// </summary>
        public int Dbw2Address
        {
            get { return _dbw2address; }
            set { _dbw2address = value; }
        }



        int _dbw2GetLength;
        /// <summary>
        /// DB2区的获取数据的长度
        /// </summary>
        public int Dbw2Getlength
        {
            get { return _dbw2GetLength; }
            set { _dbw2GetLength = value; }
        }



        string _devname;
        /// <summary>
        /// 设备名称
        /// </summary>
        public string DeviceName
        {
            get { return _devname; }
            set { _devname = value; }
        }


        /// <summary>
        /// plc向哪个db区写：DB1/DB100
        /// </summary>
        string _plc_write_db_no;
        public string Plc_write_db_no
        {
            get { return _plc_write_db_no; }
            set { _plc_write_db_no = value; }
        }

        /// <summary>
        /// wcs向哪个db区写：DB2/DB200
        /// </summary>
        string _wcs_write_db_no;
        public string Wcs_write_db_no
        {
            get { return _wcs_write_db_no; }
            set { _wcs_write_db_no = value; }
        }



        int _runstate = 3;
        int _runstate_old = 3;
        /// <summary>
        /// 0空闲；1运行；2故障；3离线；4被停用；5动作完成
        /// </summary>
        public int RunState
        {
            get { return _runstate; }
            set {
                _runstate_old = _runstate;
                _runstate = value; 
            }
        }

        public void Rollback()
        {
            _runstate = _runstate_old;
        }

        bool _havegoods;
        /// <summary>
        /// 是否载货
        /// </summary>
        public bool HaveGoods
        {
            get { return _havegoods; }
            set { _havegoods = value; }
        }
        int _controlmode;
        /// <summary>
        /// 1自动，2半自动，3手动
        /// </summary>
        public int ControlMode
        {
            get { return _controlmode; }
            set { _controlmode = value; }
        }
        int _xcoor;
        /// <summary>
        /// X坐标（列）
        /// </summary>
        public int XCoor
        {
            get { return _xcoor; }
            set { _xcoor = value; }
        }
        int _ycoor;
        /// <summary>
        /// Y坐标（层）
        /// </summary>
        public int YCoor
        {
            get { return _ycoor; }
            set { _ycoor = value; }
        }
        int _zcoor;
        /// <summary>
        /// Z坐标（1，2）排
        /// </summary>
        public int ZCoor
        {
            get { return _zcoor; }
            set { _zcoor = value; }
        }
        string _Weight;
        /// <summary>
        ///重量
        /// </summary>
        public string Weight
        {
            get { return _Weight; }
            set { _Weight = value; }
        }
        int _Height;
        /// <summary>
        ///高度
        /// </summary>
        public int Height
        {
            get { return _Height; }
            set { _Height = value; }
        }


        int _Codenumber;
        /// <summary>
        ///上报条码个数
        /// </summary>
        public int Codenumber
        {
            get { return _Codenumber; }
            set { _Codenumber = value; }
        }


        int _taskno;
        /// <summary>
        /// 设备指令索引
        /// </summary>
        public int TaskNo
        {
            get { return _taskno; }
            set { _taskno = value; }
        }
        int _status;
        /// <summary>
        /// 电气上报的任务状态
        /// </summary>
        public int Status
        {
            get { return _status; }
            set { _status = value; }
        }
        int _flag;
        /// <summary>
        /// 头状态标识
        /// </summary>
        public int Flag
        {
            get { return _flag; }
            set { _flag = value; }
        }
        int _ifKeyDevice;
        /// <summary>
        /// 是否为关键设备
        /// </summary>
        public int IfKeyDevice
        {
            get { return _ifKeyDevice; }
            set { _ifKeyDevice = value; }
        }
        int _errorCode = 0;//20130226richard.liu
        /// <summary>
        /// 设备故障代码
        /// </summary>
        public int ErrorCode
        {
            get { return _errorCode; }
            set { _errorCode = value; }
        }
        /// <summary>
        /// 给客户端传报警信息
        /// </summary>
        string _ErrorMessage = "";
        public string ErrorMessage
        {
            get { return _ErrorMessage; }
            set { _ErrorMessage = value; }
        }
        /// <summary>
        /// 给客户端传管理任务号
        /// </summary>
        int _ControlTask = 0;
        public int ControlTask
        {
            get { return _ControlTask; }
            set { _ControlTask = value; }
        }

        string _arrowLocation = "";
        /// <summary>
        /// 设备运行的目标位置（设备索引）
        /// </summary>
        public string ArrowLocation
        {
            get { return _arrowLocation; }
            set { _arrowLocation = value; }
        }

        string _CommType;
        /// <summary>
        /// 通讯类型库标识
        /// </summary>
        public string CommType
        {
            get { return _CommType; }
            set { _CommType = value; }
        }
        string _BeDetected;
        /// <summary>
        /// 被提前检测的光电组：运行标志，故障点等；负数表示检测有探物
        /// </summary>
        public string BeDetected
        {
            get { return _BeDetected; }
            set { _BeDetected = value; }
        }
        string _BindingDevice;
        /// <summary>
        /// 设备（入口处）探物检测开关的设备索引
        /// </summary>
        public string BindingDevice
        {
            get { return _BindingDevice; }
            set { _BindingDevice = value; }
        }
        string _BindingDeviceOut;
        /// <summary>
        /// 设备出口处检测开关的设备索引
        /// </summary>
        public string BindingDeviceOut
        {
            get { return _BindingDeviceOut; }
            set { _BindingDeviceOut = value; }
        }
        int _DeviceVisual;

        public int DeviceVisual
        {
            get { return _DeviceVisual; }
            set { _DeviceVisual = value; }
        }
        string _ControlName;

        public string ControlName
        {
            get { return _ControlName; }
            set { _ControlName = value; }
        }
        int _AppendBarcode;

        public int AppendBarcode
        {
            get { return _AppendBarcode; }
            set { _AppendBarcode = value; }
        }
        int _MaxSendCount;

        public int MaxSendCount
        {
            get { return _MaxSendCount; }
            set { _MaxSendCount = value; }
        }
        int _SendInterval;

        public int SendInterval
        {
            get { return _SendInterval; }
            set { _SendInterval = value; }
        }
        char _NeedOptimize;

        public char NeedOptimize
        {
            get { return _NeedOptimize; }
            set { _NeedOptimize = value; }
        }
        string _LocalIP;

        public string LocalIP
        {
            get { return _LocalIP; }
            set { _LocalIP = value; }
        }
        string _LocalPort;

        public string LocalPort
        {
            get { return _LocalPort; }
            set { _LocalPort = value; }
        }
        string _RemoteIP;

        public string RemoteIP
        {
            get { return _RemoteIP; }
            set { _RemoteIP = value; }
        }
        string _RemotePort;

        public string RemotePort
        {
            get { return _RemotePort; }
            set { _RemotePort = value; }
        }
        string _OPCProgID;

        public string OPCProgID
        {
            get { return _OPCProgID; }
            set { _OPCProgID = value; }
        }
        int _ErrorTaskNo;
        /// <summary>
        /// 发生错误的设备指令索引
        /// </summary>
        public int ErrorTaskNo
        {
            get { return _ErrorTaskNo; }
            set { _ErrorTaskNo = value; }
        }
        string _SendOutDetect;
        /// <summary>
        /// 输送机送出时需要检测的光电信号设备索引
        /// </summary>
        public string SendOutDetect
        {
            get { return _SendOutDetect; }
            set { _SendOutDetect = value; }
        }
        int[] _returnMessage;
        /// <summary>
        /// 通讯返回的信息
        /// </summary>
        public int[] ReturnMessage
        {
            get { return _returnMessage; }
            set { _returnMessage = value; }
        }
        int[] _sendMessage;
        /// <summary>
        /// 通讯发送的信息
        /// </summary>
        public int[] SendMessage
        {
            get { return _sendMessage; }
            set { _sendMessage = value; }
        }
        string _OnlyDetectIO;
        /// <summary>
        /// 判断一个设备是否只检测IO信号:1只检测IO信号
        /// </summary>
        public string OnlyDetectIO
        {
            get { return _OnlyDetectIO; }
            set { _OnlyDetectIO = value; }
        }
        string _UseCommonDB;
        /// <summary>
        /// 判断一个设备是否使用通用DB区发送指令（长输送机链的中间输送机）
        /// </summary>
        public string UseCommonDB
        {
            get { return _UseCommonDB; }
            set { _UseCommonDB = value; }
        }

        string _IfCorrelDoubleFork;
        /// <summary>
        /// 是否为堆垛机多叉关联控制
        /// </summary>
        public string IfCorrelDoubleFork
        {
            get { return _IfCorrelDoubleFork; }
            set { _IfCorrelDoubleFork = value; }
        }

        int _DoubleFork;
        /// <summary>
        /// 设备双叉属性：0，不确定；1近货叉；2远货叉
        /// </summary>
        public int DoubleFork
        {
            get { return _DoubleFork; }
            set { _DoubleFork = value; }
        }
        //20100609
        int _SerialPort;
        /// <summary>
        /// 串口序号
        /// </summary>
        public int SerialPort
        {
            get { return _SerialPort; }
            set { _SerialPort = value; }
        }
        //20100609
        string _CommSettings;
        /// <summary>
        /// 串口设置
        /// </summary>
        public string CommSettings
        {
            get { return _CommSettings; }
            set { _CommSettings = value; }
        }
        //20100714
        string _S7Connection;
        /// <summary>
        /// OPC连接ID，默认值：S7:[S7 connection_1]
        /// </summary>
        public string S7Connection
        {
            get { return _S7Connection; }
            set { _S7Connection = value; }
        }

        int _SplitByte;
        /// <summary>
        /// 20101118设备光电开关占用的字节
        /// </summary>
        public int SplitByte
        {
            get { return _SplitByte; }
            set { _SplitByte = value; }
        }


        //四向车用了这个有货没货
        int _SplitByte_0;
        public int SplitByte_0
        {
            get { return _SplitByte_0; }
            set { _SplitByte_0 = value; }
        }

        int _SplitByte_1;
        public int SplitByte_1
        {
            get { return _SplitByte_1; }
            set { _SplitByte_1 = value; }
        }

        int _SplitByte_2;
        public int SplitByte_2
        {
            get { return _SplitByte_2; }
            set { _SplitByte_2 = value; }
        }
        int _SplitByte_3;
        public int SplitByte_3
        {
            get { return _SplitByte_3; }
            set { _SplitByte_3 = value; }
        }
        int _SplitByte_4;

        public int SplitByte_4
        {
            get { return _SplitByte_4; }
            set { _SplitByte_4 = value; }
        }
        int _SplitByte_5;

        public int SplitByte_5
        {
            get { return _SplitByte_5; }
            set { _SplitByte_5 = value; }
        }
        int _SplitByte_6;

        public int SplitByte_6
        {
            get { return _SplitByte_6; }
            set { _SplitByte_6 = value; }
        }
        int _SplitByte_7;

        public int SplitByte_7
        {
            get { return _SplitByte_7; }
            set { _SplitByte_7 = value; }
        }

        int _ManTaskReserve;
        /// <summary>
        /// 调度任务逻辑预约锁
        /// </summary>
        public int ManTaskReserve
        {
            get { return _ManTaskReserve; }
            set { _ManTaskReserve = value; }
        }
        bool _logicHaveGoods;
        /// <summary>
        /// 是否逻辑有物：数据库对应字段F_HaveGoods值为1时表示逻辑有物
        /// </summary>
        public bool LogicHaveGoods
        {
            get { return _logicHaveGoods; }
            set { _logicHaveGoods = value; }
        }
        string _haveGoodsMeg;
        /// <summary>
        /// 是否有货 汉字
        /// </summary>
        public string HaveGoodsMeg
        {
            get { return _haveGoodsMeg; }
            set { _haveGoodsMeg = value; }
        }
        string _ReadSubscription;
        /// <summary>
        /// 读订阅开始的设备索引
        /// </summary>
        public string ReadSubscription
        {
            get { return _ReadSubscription; }
            set { _ReadSubscription = value; }
        }
        private string _UnControl;

        public string UnControl
        {
            get { return _UnControl; }
            set { _UnControl = value; }
        }
        //20120820
        private int _forkamount;
        /// <summary>
        /// 堆垛机货叉数量：1,2,3。。。
        /// </summary>
        public int ForkAmount
        {
            get { return _forkamount; }
            set { _forkamount = value; }
        }
        private int _stackReach;
        /// <summary>
        /// 堆垛机货叉进深：1代表单进伸；2代表双进伸
        /// </summary>
        public int StackReach
        {
            get { return _stackReach; }
            set { _stackReach = value; }
        }
        private int _mutexStack;
        /// <summary>
        /// 互斥堆垛机
        /// </summary>
        public int MutexStack
        {
            get { return _mutexStack; }
            set { _mutexStack = value; }
        }
        private int _virtualStack;
        /// <summary>
        /// 多个垛机同轨时的虚拟堆垛机
        /// </summary>
        public int VirtualStack
        {
            get { return _virtualStack; }
            set { _virtualStack = value; }
        }
        private int _stackAbendOut;
        /// <summary>
        /// 堆垛机放货重时的异常口
        /// </summary>
        public int StackAbendOut
        {
            get { return _stackAbendOut; }
            set { _stackAbendOut = value; }
        }
        private string _stackZeroColLayer;
        /// <summary>
        /// 堆垛机的零点列和层坐标“3,1”代表零点是3列1层
        /// </summary>
        public string StackZeroColLayer
        {
            get { return _stackZeroColLayer; }
            set { _stackZeroColLayer = value; }
        }
        private string _specialZXArea;
        /// <summary>
        /// 互斥垛机无法到达的区域"排,起始列-终止列;排,起始列-终止列"
        /// </summary>
        public string SpecialZXArea
        {
            get { return _specialZXArea; }
            set { _specialZXArea = value; }
        }
        private string _PRIZXArea;
        /// <summary>
        /// 两个垛机均可到达，本垛机优先考虑的区域"排,起始列-终止列;排,起始列-终止列"
        /// </summary>
        public string PRIZXArea
        {
            get { return _PRIZXArea; }
            set { _PRIZXArea = value; }
        }
        private int _Sequence;
        /// <summary>
        /// 堆垛机坐标由小到大的排序编号
        /// </summary>
        public int Sequence
        {
            get { return _Sequence; }
            set { _Sequence = value; }
        }
        private string _ifClearDB1;
        /// <summary>
        /// 设备报告运行时，是否清除DB1数据
        /// </summary>
        public string IfClearDB1
        {
            get { return _ifClearDB1; }
            set { _ifClearDB1 = value; }
        }
        string _devname_english;
        /// <summary>
        /// 设备英文名称
        /// </summary>
        public string DeviceName_English
        {
            get { return _devname_english; }
            set { _devname_english = value; }
        }
        string _BeDetected1;
        public string BeDetected1
        {
            get { return _BeDetected1; }
            set { _BeDetected1 = value; }

        }
        string _BeDetected2;
        public string BeDetected2
        {
            get { return _BeDetected2; }
            set { _BeDetected2 = value; }

        }
        string _BeDetected3;
        public string BeDetected3
        {
            get { return _BeDetected3; }
            set { _BeDetected3 = value; }

        }
        string _BeDetected4;
        public string BeDetected4
        {
            get { return _BeDetected4; }
            set { _BeDetected4 = value; }

        }  
        
        /// <summary>
        /// 通信配置项的参数
        /// </summary>
        string _DeviceParams;
        public string DeviceParams
        {
            get { return _DeviceParams; }
            set { _DeviceParams = value; }

        }

        /// <summary>
        /// 当前设备禁用标识
        /// </summary>
        string _DeviceRoutes;
        public string DeviceRoutes
        {
            get { return _DeviceRoutes; }
            set { _DeviceRoutes = value; }

        }  
        
        
        /// <summary>
        /// 设备状态禁用 标识  0是可用 1是禁用
        /// </summary>
        int _DeviceDisable;
        public int DeviceDisable
        {
            get { return _DeviceDisable; }
            set { _DeviceDisable = value; }

        }

        /// <summary>
        /// X运动方向  0: 子轨方向（Y向）1: 主轨方向（X向）
        /// </summary>
        int _TowardX;
        public int TowardX
        {
            get { return _TowardX; }
            set { _TowardX = value; }

        }
        /// <summary>
        /// 四向车有货无货状态 0 是有托盘  1 是无托盘
        /// </summary>
        int _PalletState;
        public int PalletState
        {
            get { return _PalletState; }
            set { _PalletState = value; }

        }

        /// <summary>
        /// 设备类型
        /// </summary>
        string _DeviceType;
        public string DeviceType
        {
            get { return _DeviceType; }
            set { _DeviceType = value; }

        }

        /// <summary>
        /// 驱动类型
        /// </summary>
        Type _DeviceDriver;
        public Type DeviceDriver
        {
            get { return _DeviceDriver; }
            set { _DeviceDriver = value; }

        }

        /// <summary>
        /// 驱动类型
        /// </summary>
        JObject _Parameter;
        public JObject Parameter
        {
            get { return _Parameter; }
            set { _Parameter = value; }

        }

        /// <summary>
        /// 存放上次订阅推送值的   用来左对比过滤用的
        /// </summary>
        JObject _valuePre;
        public JObject ValuePre
        {

            get { return _valuePre; }
            set { _valuePre = value; }

        }



        /// <summary>
        /// 四向车手动 自动状态
        /// </summary>
        int _hand_Status;
        public int handStatus
        {
            get { return _hand_Status; }
            set { _hand_Status = value; }

        }


        /// <summary>
        /// 当前命令类型  四向车 时时上报的 RCS 下发的命令字
        /// </summary>
        int _commandType;
        public int CommandType
        {
            get { return _commandType; }
            set { _commandType = value; }

        }

        /// <summary>
        /// 当前命令状态
        /// </summary>
        int _commandState;
        int _commandState_old;
        public int CommandState
        {

            get { return _commandState; }
            set
            {
                _commandState_old = _commandState;
                _commandState = value;
            }
        }

        public void RollbackCommandState()
        {
            _commandState = _commandState_old;
        }



        /// <summary>
        /// 当前命令序列号
        /// </summary>
        int _commandID;
        public int CommandID
        {
            get { return _commandID; }
            set { _commandID = value; }
        }


        /// <summary>
        /// 缓存命令序列号   
        /// </summary>

        int _bufCommandID;
        public int BufferCommandID
        {
            get { return _bufCommandID; }
            set { _bufCommandID = value; }
        }



        /// <summary>
        /// 缓存命令状态
        /// </summary>
        int _bufCommandState;
        public int BufferCommandState
        {
            get { return _bufCommandState; }
            set { _bufCommandState = value; }

        }

        /// <summary>
        /// 四向车对应的大任务号 
        /// </summary>
        int _taskID;
        public int TaskID
        {
            get { return _taskID; }
            set { _taskID = value; }

        }

        /// <summary>
        /// 四向车对应的任务标志 Update KUn 2.0
        /// </summary>
        int _taskFlag;
        public int TaskFlag
        {
            get { return _taskFlag; }
            set { _taskFlag = value; }
        }


        /// <summary>
        /// 当前列号
        /// </summary>
        int _bay;
        public int Bay
        {

            get { return _bay; }
            set { _bay = value; }

        }


        /// <summary>
        /// 当前排号
        /// </summary>
        int _row;
        public int Row
        {
            get { return _row; }
            set { _row = value; }
        }

        /// <summary>
        /// 当前车的高低中位 1：低位 2：中位 3:高位  0：不在位置
        /// </summary>
        int _highStatus;
        public int HighStatus
        {
            get { return _highStatus; }
            set { _highStatus = value; }
        }
        /// <summary>
        /// 当前层号
        /// </summary>
        int _tier;
        public int Tier
        {
            get { return _tier; }
            set { _tier = value; }
        }


        /// <summary>
        /// 电池电量
        /// </summary>
        int _batteryStatus;
        public int BatteryStatus
        {
            get { return _batteryStatus; }
            set { _batteryStatus = value; }

        }

        /// <summary>
        /// 工作状态  0 故障  1 正常
        /// </summary>
        int _faultState;
        public int FaultState
        {
            get { return _faultState; }
            set { _faultState = value; }

        }

        /// <summary>
        /// 运动状态 0 - 停止  1 - 移动
        /// </summary>
        int _motionStatus;
        public int MotionStatus
        {
            get { return _motionStatus; }
            set { _motionStatus = value; }

        }

        /// <summary>
        /// 底电量 0 正常  1低电量异常
        /// </summary>
        int _lowBattery;
        public int LowBattery
        {
            get { return _lowBattery; }
            set { _lowBattery = value; }

        }


        /// <summary>
        /// 充电状态 0 未在充电任务中  1 充电任务中
        /// </summary>
        int _chargeStatus;
        public int ChargeStatus
        {
            get { return _chargeStatus; }
            set { _chargeStatus = value; }

        }

        /// <summary>
        /// 满电状态  0 未满电   1满电 
        /// </summary>
        int _fullBattery;
        public int FullBattery
        {
            get { return _fullBattery; }
            set { _fullBattery = value; }
        }
        /// <summary>
        /// 是否回调
        /// 0:未回调
        /// 1：回调中
        /// </summary>
        int _callBackStatus=1;
        public int CallBackStatus
        {
            get { return _callBackStatus; }
            set { _callBackStatus = value; }
        }
        /// <summary>
        /// 移动速度 四向车
        /// </summary>
        float _speed;
        public float Speed
        {

            get { return _speed; }
            set { _speed = value; }

        }

        /// <summary>
        /// 托盘条码
        /// </summary>
        string _palletID;
        public string PalletID
        {

            get { return _palletID; }
            set { _palletID = value; }

        }

        /// <summary>
        ///当前位置
        /// </summary>
        string _CurrentLocal;
        public string CurrentLocal
        {

            get { return _CurrentLocal; }
            set { _CurrentLocal = value; }

        }
        /// <summary>
        /// 故障码 1
        /// </summary>
        int _faultCode1;
        public int FaultCode1
        {
            get { return _faultCode1; }
            set { _faultCode1 = value; }
        }
        /// <summary>
        /// 故障码2
        /// </summary>
        int  _faultCode2;
        public int FaultCode2
        {
            get { return _faultCode2; }
            set { _faultCode2 = value; }

        }

        /// <summary>
        ///检验货位
        /// </summary>
        string _CheackCell;
        public string CheackCell
        {

            get { return _CheackCell; }
            set { _CheackCell = value; }

        }

        /// <summary>
        ///检验车辆
        /// </summary>
        string _CheackVehical;
        public string CheackVehical
        {

            get { return _CheackVehical; }
            set { _CheackVehical = value; }

        }
        /// <summary>
        ///当前锁
        /// </summary>
        string _CheackLocked;
        public string CheackLocked
        {

            get { return _CheackLocked; }
            set { _CheackLocked = value; }

        }
        /// <summary>
        /// 小车报警串原来
        /// </summary>
        string _faultCodeOld;
        public string FaultCodeOld
        {
            get { return _faultCodeOld; }
            set { _faultCodeOld = value; }
        }

        /// <summary>
        /// 小车报警串
        /// </summary>
        string _faultCodeList;
        public string FaultCodeList
        {
            get { return _faultCodeList; }
            set { _faultCodeList = value; }
        }

    }

}
