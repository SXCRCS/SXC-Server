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
    public class Rms_vehicles
    {
        /// <summary>
        /// 主键ID  车号 ！
        /// </summary>
        [Identifier(true)]
        public int rms_id { get; set; }


        /// <summary>
        /// 四向车名称
        /// </summary>
        public string rms_name { get; set; }

        /// <summary>
        /// 四向车坐标
        /// </summary>
        public string current_cell { get; set; }

        /// <summary>
        ///四向车上报的真实坐标，与current_cell相同或是0
        /// </summary>
        public string real_cell { get; set; }

        ///// <summary>
        ///// 例子KUn   [Computed] 特性 是用来标记这个属性不是存储在数据库中是通过视图或者内存记录的
        ///// </summary>
        //[Computed]
        //public int ERROR_DURATION { get; set; }

        /// <summary>
        /// rms自动控制。0-该车不自动分配任务，1-自动分配任务
        /// </summary>
        public int auto { get; set; }

        /// <summary>
        /// 遥控器手动，1-自动，2-手动
        /// </summary>
        public int hand_status { get; set; }

        /// <summary>
        /// 电量百分比
        /// </summary>
        public int battey { get; set; }

        /// <summary>
        ///0-未充电，1-充电中
        /// </summary>
        public int batteing { get; set; }

        /// <summary>
        /// 四向车IP
        /// </summary>
        public string rms_ip { get; set; }

        /// <summary>
        /// 端口号(预留)
        /// </summary>
        public int port { get; set; }

        /// <summary>
        /// 四向车状态 1 在线待机  2 正常 30报警 正常 其他值故障
        /// </summary>
        public int rms_status { get; set; }
        /// <summary>
        /// 四向车当前层。1-一层，2-二层
        /// </summary>
        public int current_layer { get; set; }
        /// <summary>
        ///顶升状态 1是顶升低位  2是顶升高位
        /// </summary>
        public int jack_status { get; set; }
        /// <summary>
        ///0-未连接，1-已连接
        /// </summary>
        public int connected { get; set; }

        /// <summary>
        ///创建时间
        /// </summary>
        public DateTime? create_time { get; set; }

        /// <summary>
        ///更新时间
        /// </summary>
        public DateTime? update_time { get; set; }

        /// <summary>
        ///等待其他车辆
        /// </summary>
        public string wait_other { get; set; }
        /// <summary>
        ///车身光电
        /// </summary>
        public int split { get; set; }
        /// <summary>
        /// 1-开启详细日志，0-关闭详细日志
        /// </summary>
        public int logging { get; set; }
        /// <summary>
        /// 当前车正在执行的任务号   无任务任务号为0
        /// </summary>
        public int task_no { get; set; }
        /// <summary>
        /// 当前车执行的前序任务的任务号
        /// </summary>
        public int? previousTask_no { get; set; }

     
    }
}
