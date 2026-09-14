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
    public class RMSTasks
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        ///    [Identifier(true)]
        ///    

        [Identifier(true)]
        public long Task_id { get; set; }


        /// <summary>
        /// 任务号（WCS的任务号）
        /// </summary>
        public long Task_no { get; set; }

        /// <summary>
        /// 关联任务id  四向车大任务表中关联的WMSIO_Control 来的任务   -1代表自己插入的任务
        /// </summary>
        public long Relative_task_no { get; set; }

        /// <summary>
        ///开始设备
        /// </summary>
        public int Start_Device { get; set; }

        ///// <summary>
        ///// 例子KUn   [Computed] 特性 是用来标记这个属性不是存储在数据库中是通过视图或者内存记录的
        ///// </summary>
        //[Computed]
        //public int ERROR_DURATION { get; set; }

        /// <summary>
        /// 起点货位
        /// </summary>
        public string Start_cell { get; set; }

        /// <summary>
        /// 终点设备
        /// </summary>
        public int End_Device { get; set; }

        /// <summary>
        /// 终点货位
        /// </summary>
        public string End_Cell { get; set; }

        /// <summary>
        ///当前执行到哪个货位
        /// </summary>
        public string Current_Cell { get; set; }

        /// <summary>
        /// 四向车id
        /// </summary>
        public int Rms_Id { get; set; }

        /// <summary>
        /// 四向车编号
        /// </summary>
        public int Rms_no { get; set; }

        /// <summary>
        /// 托盘条码
        /// </summary>
        public string pallet_barcode { get; set; }
        /// <summary>
        /// 任务状态
        /// 0- 任务初始化
        /// 1- 小车导航去起点
        /// 2 - 小车取货
        /// 3 - 小车导航去终点
        /// 4 - 小车放货
        /// 5-已经生成放货指令
        /// 600 - 未送货的任务 取消该车辆 重新进行分车
        /// 900 - 任务取消
        /// 999 - 任务完成
        /// </summary>
        public int status { get; set; }
        /// <summary>
        ///如果是避让任务，则原任务的条码，用来判断车上逻辑有货和逻辑无货
        /// </summary>
        public string origin_pallet_barcode { get; set; }
        /// <summary>
        /// 回库和入库任务，四向车取货完成标志
        /// </summary>
        public int deal_flag { get; set; }

        /// <summary>
        ///任务优先级，越大越高
        /// </summary>
        public int task_level { get; set; }

        /// <summary>
        ///备注
        /// </summary>
        public string remark { get; set; }

        /// <summary>
        ///任务类型：99-充电，100-避让  2出库任务类型  1 入库是1 3移库
        ///100 - 避让
        ///200-空车避让
        ///99- 充电任务
        ///97-开始充电任务
        ///98-解除充电
        ///
        /// </summary>
        public int task_kind { get; set; }
        /// <summary>
        ///避让任务是否返回原点
        /// </summary>
        public int? br_back { get; set; }
        /// <summary>
        /// 开始时间
        /// </summary>
        public DateTime? start_time { get; set; }
        /// <summary>
        ///结束时间    
        /// </summary>
        public string? end_time { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime? create_time { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime? update_time { get; set; }
        /// <summary>
        /// 四向车发生避让后，需要等待其他车经过后才能执行
        /// </summary>
        public string wait_rms { get; set; }
        /// <summary>
        /// 暂时挂起，可以被其他车避障
        /// </summary>
        public long suspend { get; set; }
        /// <summary>
        ///取货完成，给wms发10，置标志位1
        /// </summary>
        public int wms_flag { get; set; }
       /// <summary>
       /// 起点层
       /// </summary>
        public int Start_Z { get; set; }
        /// <summary>
        /// 终点层
        /// </summary>
        public int End_Z { get; set;}

        /// <summary>
        /// 完善思路 车送货送不了时候 RMS 判断无法送货的任务 标记此字段  统一向WMS申请改终点
        /// </summary>
        public int Error_SplitStatus { get; set;}
        /// <summary>
        /// 换层进车锁
        /// </summary>
        public int ChangerLayerLockedIn { get; set;}
        /// <summary>
        /// 换层出车锁
        /// </summary>
        public int ChangerLayerLockedOut { get; set;}



        public int CannelVehical { get; set;}

        public string RemarkGuid { get; set; }
    }
}
