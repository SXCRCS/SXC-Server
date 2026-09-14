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
    public class Rms_instructions
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public long instructions_Id { get; set; }


        /// <summary>
        /// 任务号 WCS下发的
        /// </summary>
        public long task_no { get; set; }

        /// <summary>
        /// 指令号  小任务号
        /// </summary>
        public int instructions_no { get; set; }

        /// <summary>
        /// 任务类型  1是toStart  2 是 getGoods 3 是toEnd 4是putGoods    
        /// </summary>
        public int task_kind { get; set; }


        /// <summary>
        /// 指令等级
        /// </summary>
        public int instructions_level { get; set; }

        /// <summary>
        /// 四向车编号
        /// </summary>
        public int rms_no { get; set; }

        /// <summary>
        /// 备注信息
        /// </summary>
        public string? remark { get; set; }

        /// <summary>
        /// 设备指令索引 1是去起点（直行）  2 先换向在直行  3 取货 4卸货 5 充电开始 6 充电结束  发600 是异常解除
        /// </summary>
        public int device_command_index { get; set; }

        /// <summary>
        /// 执行状态
        /// </summary>
        public int status { get; set; }

        /// <summary>
        /// 开始货位
        /// </summary>
        public string start_cell { get; set; }

        /// <summary>
        /// 终点货位
        /// </summary>
        public string end_cell { get; set; }
        /// <summary>
        /// 当前货位
        /// </summary>
        public string? current_cell { get; set; }
        /// <summary>
        /// 当前指令锁定的货位
        /// </summary>
        public string locked_cell { get; set; }
        /// <summary>
        /// 多锁定的一个货位
        /// </summary>
        public string? another_locked_cell { get; set; }
        /// <summary>
        /// 托盘条码
        /// </summary>
        public string pallet_barcode { get; set; }

        /// <summary>
        /// 发送次数
        /// </summary>
        public int send_count { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime? create_time { get; set; }

        /// <summary>
        /// 发送时间
        /// </summary>
        public DateTime? send_time { get; set; }
        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime? update_time { get; set; }
        /// <summary>
        /// 从物流线取货后，给物流线发信号
        /// </summary>
        public int write_conveyor_safe { get; set; }
        /// <summary>
        ///每条指令只能提前走一次    
        /// </summary>
        public int? run_fast { get; set; }

        /// <summary>
        /// 提前升降，每条指令只发一次
        /// </summary>
        public int pre_up_down { get; set; }
        /// <summary>
        /// 2出库任务类型  1 入库是1 3移库
        /// 100 - 避让 任务类型：99-充电，100-避让  
        /// 200-空车避让
        /// 99- 充电任务
        /// 97-开始充电任务
        /// 98-解除充电
        /// </summary>
        public int CommandType { get; set; }


        public int instructions_no_send { get; set; }

        /// <summary>
        /// 缓存的终点位置
        /// </summary>
        public string Cache_end_cell { get; set; }
        /// <summary>
        /// 缓存的锁
        /// </summary>
        public string Cache_locked_cell { get; set; }


        /// <summary>
        /// 直行 + 直行标识
        /// </summary>
        public int ForwardRunAndRun { get; set; }


        /// <summary>
        /// 超过20个格子的修改过了置标志位  
        /// </summary>
        public int MoreThan20 { get; set; }

        /// <summary>
        /// Update KUn 3.0 新增 接收更新直行循环字段
        /// </summary>
        public int MoreThan20Rec { get; set; }



        public int orderIndex { get; set; }

        /// <summary>
        /// 默认 off    
        /// 过门on
        /// </summary>
        public string ifPassDoor { get; set; }

        public string DoorClosingSign { get; set; }


        /// <summary>
        /// Update KUn 3.0
        /// 上一个终点
        /// </summary>
        public string lastEndCell { get; set; }


        /// <summary>
        /// Update KUn 3.0 数据类型 要写varchar(1500)
        /// 当前任务最后的终点  
        /// </summary>
        public string Cache_end_cell_Last { get; set; }

        public string LastHandleTime { get; set; }
        public string LastLocked { get; set; }
        

    }
}
