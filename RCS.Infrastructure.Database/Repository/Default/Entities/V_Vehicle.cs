using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    //KUn  WCS 四向车对应车表Entity
    public class V_Vehicle : IEntity
    {
        /// <summary>
        /// 主键ID
        /// </summary>
  
        public int rms_id { get; set; }

        /// <summary>
        /// 四向车坐标
        /// </summary>
        public string current_cell { get; set; }

        /// <summary>
        ///四向车上报的真实坐标，与current_cell相同或是0
        /// </summary>
        public string real_cell { get; set; }



        /// <summary>
        /// rms自动控制。0-该车不自动分配任务，1-自动分配任务
        /// </summary>
        public int? auto { get; set; }

        /// <summary>
        /// 遥控器手动，1-自动，2-手动
        /// </summary>
        public int? hand_status { get; set; }

        /// <summary>
        /// 电量百分比
        /// </summary>
        public int? battey { get; set; }

        /// <summary>
        ///0-未充电，1-充电中
        /// </summary>
        public int? batteing { get; set; }

        /// <summary>
        /// 四向车IP
        /// </summary>
        public string? rms_ip { get; set; }

        /// <summary>
        /// 端口号(预留)
        /// </summary>
        public int? port { get; set; }

        /// <summary>
        /// 四向车状态 0 停止 1运行
        /// </summary>
        public int? rms_status { get; set; }
        /// <summary>
        /// 四向车当前层。1-一层，2-二层
        /// </summary>
        public int? current_layer { get; set; }
        /// <summary>
        ///0-未连接，1-已连接
        /// </summary>
        public int? connected { get; set; }


        /// 当前车正在执行的任务号  正在执行任务 是当前任务号  没执行任务 任务号为0
        /// </summary>
        public int? task_no { get; set; }
    }


}
