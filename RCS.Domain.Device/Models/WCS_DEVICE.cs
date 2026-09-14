using Kean.Domain.Device.Enums;
using Kean.Infrastructure.Database;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Device.Models
{
    /// <summary>
    /// 四向车对应的models 类型属性  表 用来操作数据库
    /// </summary>
    public class WCSDEVICE
    {
        /// <summary>
        /// 主键ID 预留2个编号   WCS唯一索引就可一配置2个  以后变更业主要的名称用   无关紧要
        /// </summary>
        [Identifier(true)]

        public int DeviceId { get; set; }

        /// <summary>
        ///设备编码
        /// </summary>
        public int DeviceNo { get; set; }

        /// <summary>
        /// 设备类型
        /// </summary>
        public int device_kind { get; set; }

        /// <summary>
        /// 设备名称
        /// </summary>
        public string device_name { get; set; }

        /// <summary>
        ///PLC写的地址，PC读
        /// </summary>
        public int? plc_write_address { get; set; }


        /// <summary>
        ///wcs写的地址，PLC读
        /// </summary>
        public int? wcs_write_address { get; set; }

        /// <summary>
        /// PLC写的地址长度
        /// </summary>
        public int? plc_write_length { get; set; }

        /// <summary>
        /// wcs写的地址长度
        /// </summary>
        public int? wcs_write_length { get; set; }

        /// <summary>
        ///plc向哪个db区写：DB1/DB100
        /// </summary>
        public string plc_write_db_no { get; set; }

        /// <summary>
        /// wcs向哪个db区写：DB2/DB200
        /// </summary>
        public string wcs_write_db_no { get; set; }

        /// <summary>
        /// 关键设备
        /// </summary>
        public int? key_device { get; set; }

        /// <summary>
        /// 订阅组，多个设备统一订阅
        /// </summary>
        public string read_subscription { get; set; }
        /// <summary>
        /// 通讯类型
        /// </summary>
        public string comm_type { get; set; }
        /// <summary>
        ///双叉关联：0-非双叉；1-双叉
        /// </summary>
        public int? double_fork { get; set; }
        /// <summary>
        /// 错误编码/报警编码
        /// </summary>
        public int? error_code { get; set; }

        /// <summary>
        ///0-无货；1-有货
        /// </summary>
        public int? have_goods { get; set; }

        /// <summary>
        ///正在执行的任务号task_no表示设备的锁定状态，0：空闲可用；-1：设备停用
        /// </summary>
        public int? lock_status { get; set; }
        /// <summary>
        ///发生报警时的任务号
        /// </summary>
        public int? error_task_no { get; set; }
        /// <summary>
        /// 最大自动重发次数
        /// </summary>
        public int?  max_send_count { get; set; }
        /// <summary>
        ///自动重发间隔 
        /// </summary>
        public int? send_interval { get; set; }
        /// <summary>
        /// 本地ip
        /// </summary>
        public string? local_ip { get; set;}
        /// <summary>
        /// 本地端口
        /// </summary>
        public string? local_port { get; set;}

        /// <summary>
        /// 远端ip
        /// </summary>
        public string? remote_ip { get; set;}

        /// <summary>
        /// 远端端口
        /// </summary>
        public string? remote_port { get; set;}

        /// <summary>
        /// 托盘条码
        /// </summary>
        public string? pallet_barcode { get; set;}


        /// <summary>
        /// 通讯连接的设置
        /// </summary>
        public string? connection_setting { get; set;}
        public DateTime? update_time { get; set; }
        /// <summary>
        /// 设备状态
        /// </summary>
        public string? device_status { get; set;}

        public DeviceState State { get; set;}

        public string? BeDetected1 { get; set; }
        public string? BeDetected2 { get; set; }
        public string? BeDetected3 { get; set; }
        public string? BeDetected4 { get; set; }
        /// <summary>
        /// 配置通信连接类型，哪个PLC，读和写的标签  是JSOn 串
        /// </summary>
        public string DEVICE_PARAMS { get; set; }
        /// <summary>
        /// 当前设备关联的路径ID 给WMS 更新路径用的
        /// </summary>
        public string Routes { get; set; }
        /// <summary>
        /// 设备禁用的 防止公用一个字段状态互相变化 设备禁用就 判断当前字段
        /// </summary>
        public int? DEVCE_DISABLE { get; set; }

        /// <summary>
        /// 设备驱动类型 用于反射取协议的
        /// </summary>
        public string DEVICE_TYPE { get; set; }


        /// <summary>
        /// 设备参数
        /// </summary>
        public JObject Parameter { get; set; }


        /// <summary>
        /// 设备驱动  就是用哪个协议解析当前设备  给对应PLC或者其他设备发送任务
        /// </summary>
        public Type Driver { get; set; }


        /// <summary>
        /// 负载量  开关做与运算   给前端推送用的
        /// </summary>
        public int Loaded { get; set; }


        /// <summary>
        /// 指令 小任务号
        /// </summary>
        public int Instruction { get; set; }


        /// <summary>
        /// 实时数据   订阅上来的时时数据存储
        /// </summary>
        public JObject Data { get; set; }


        /// <summary>
        /// 故障码 前端用的
        /// </summary>
        public int Error { get; set; }

        /// <summary>
        /// 新加的 没用的 没写到的但是报错程序启动不了
        /// </summary>
        public DateTime Timestamp { get; set; }
    }
}
