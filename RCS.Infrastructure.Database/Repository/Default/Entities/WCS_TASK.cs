using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    //KUn  WCS 四向车对应的大任务表Entity
    public class WCS_TASK : IEntity
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public int tasks_id { get; set; }

        /// <summary>
        /// 任务号（WCS的任务号）
        /// </summary>
        public int tasks_no { get; set; }

        /// <summary>
        /// 任务类型
        /// </summary>
        public int task_kind { get; set; }

        /// <summary>
        /// 关联任务ID
        /// </summary>
        public int relative_task_no { get; set; }

        /// <summary>
        ///托盘条码 
        /// </summary>
        public string pallet_barcode { get; set; }


        /// <summary>
        /// 任务等级
        /// </summary>
        public int task_level { get; set; }

        /// <summary>
        /// 开始设备
        /// </summary>
        public string start_device { get; set; }

        /// <summary>
        /// 开始货位
        /// </summary>
        public string start_cell { get; set; }

        /// <summary>
        ///终点设备
        /// </summary>
        public string end_device { get; set; }

        /// <summary>
        /// 终点货位
        /// </summary>
        public string end_cell { get; set; }

        /// <summary>
        /// 状态
        /// </summary>
        public int status { get; set; }

        /// <summary>
        /// 起点货位的组，出库和倒库时限制执行
        /// </summary>
        public string start_group { get; set; }
        /// <summary>
        /// 错误编码
        /// </summary>
        public string error_code { get; set; }
        /// <summary>
        ///拆分完成
        /// </summary>
        public int split_ok { get; set; }
        /// <summary>
        /// 巷道
        /// </summary>
        public int laneway { get; set; }

        /// <summary>
        ///堆垛机/四向车
        /// </summary>
        public int stack { get; set; }

        /// <summary>
        ///当前位置
        /// </summary>
        public string current_location { get; set; }
        /// <summary>
        ///备注
        /// </summary>
        public string remark { get; set; }
        /// <summary>
        /// 开始时间
        /// </summary>
        public DateTime create_time { get; set; }
        /// <summary>
        ///结束时间    
        /// </summary>
        public string update_time { get; set; }


        /// <summary>
        /// WMS对应的大任务类型
        /// </summary>
        public int ManageTaskKindIndex { get; set; }
        /// <summary>
        /// 起始货位编码
        /// </summary>
        public string STARTWAREHOUSE { get; set; }
        /// <summary>
        /// 终点货位编码
        /// </summary>
        public string ENDWAREHOUSE { get; set; }

        /// <summary>
        /// WMS任务的起点
        /// </summary>
        public string WMSSTART { get; set; }

        /// <summary>
        /// WMS任务的终点
        /// </summary>
        public string WMSEND { get; set; }



    }
}
