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
    public class WCSCELL
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        public long cell_Id { get; set; }


        /// <summary>
        /// 对应的立库
        /// </summary>
        public string ware_house { get; set; }

        /// <summary>
        /// 巷道号
        /// </summary>
        public int lane_way { get; set; }

        /// <summary>
        /// WCS货位编码
        /// </summary>
        public string cell_code { get; set; }

        ///// <summary>
        ///// 例子KUn   [Computed] 特性 是用来标记这个属性不是存储在数据库中是通过视图或者内存记录的
        ///// </summary>
        //[Computed]
        //public int ERROR_DURATION { get; set; }

        /// <summary>
        /// WMS货位编码
        /// </summary>
        public string cell_code_wms { get; set; }

        /// <summary>
        /// rms货位编码（坐标）（对应的1，2，3，4，5，6）
        /// </summary>
        public string cell_code_rms { get; set; }

        /// <summary>
        /// X偏移量
        /// </summary>
        public int x_seer { get; set; }

        /// <summary>
        /// Y偏移量
        /// </summary>
        public int y_seer { get; set; }

        /// <summary>
        /// 货位类型:1-货位，10-道路，-1-柱子
        /// </summary>
        public int cell_type { get; set; }

        /// <summary>
        /// 1是边缘，0不边缘
        /// </summary>
        public int is_edge { get; set; }

        /// <summary>
        /// 货位组，同一组货位的标志，两端的CellCode拼接
        /// </summary>
        public string group_cell { get; set; }
        /// <summary>
        /// 区域，每个区域有各自的车上限
        /// </summary>
        public int area { get; set; }
        /// <summary>
        /// wcs货位状态：0-空闲，1-有货
        /// </summary>
        public int cell_status { get; set; }
        /// <summary>
        /// rms货位状态：0-空闲，1-有四向车
        /// </summary>
        public int cell_status_rms { get; set; }
        /// <summary>
        /// wcs运行状态：0-空闲，1-锁定/运行
        /// </summary>
        public int run_status { get; set; }

        /// <summary>
        /// rms运行状态：0-空闲，n-有几辆四向车锁定
        /// </summary>
        public int run_status_rms { get; set; }

        /// <summary>
        /// 层坐标
        /// </summary>
        public int f_z { get; set; }

        /// <summary>
        /// 排
        /// </summary>
        public int f_x { get; set; }
        /// <summary>
        /// 列
        /// </summary>
        public int f_y { get; set; }
        /// <summary>
        /// 托盘号
        /// </summary>
        public string pallet_barcode { get; set; }
        /// <summary>
        ///特殊位置，生成避让任务的终点     
        /// </summary>
        public string stack { get; set; }

        /// <summary>
        /// 母轨还是子轨。1-子轨
        /// </summary>
        public int double_fork { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime? create_time { get; set; }
        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime? update_time { get; set; }
        /// <summary>
        /// 修改者Id
        /// </summary>
        public bool is_delete { get; set; }
        /// <summary>
        /// 修改者Id
        /// </summary>
        /// <summary>
        /// 方向 ，r=1向右，L=2左，u=4上，d=8下
        /// </summary>
        public string GroupDirection { get; set; }
        /// <summary>
        /// 通道方向 R=1向右，L=2左，U=4上，D=8下
        /// </summary>
        public string ChannelDirection { get; set; }


        /// <summary>
        /// 出库站台关联的入库站台
        /// </summary>
        public string cell_InRelation { get; set; }

        /// <summary>
        /// 预约货位 满载时候 为了让货能走货位  
        /// </summary>
        public int ReserveStorge { get; set; }
        /// <summary>
        /// 拥堵系数
        /// </summary>
        public int coefficient { get; set; }



        /// <summary>
        /// 预约货位 满载时候 为了让货能走货位  
        /// </summary>
        public string Guid { get; set; }

        public string MappingStation { get; set; }

    }
}
