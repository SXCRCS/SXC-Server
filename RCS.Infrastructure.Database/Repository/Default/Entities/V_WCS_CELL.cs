using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    //KUn  WCS 四向车对应的货位表Entity
    public class RCS_WCSCELL : IEntity
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public long cell_Id { get; set; }


        /// WCS货位编码
        /// </summary>
        public string cell_code { get; set; }


        /// <summary>
        /// WMS货位编码
        /// </summary>
        public string cell_code_wms { get; set; }

        /// <summary>
        /// rms货位编码（坐标）对应rms的排列层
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
        /// wcs货位状态：0-空闲，1-有货
        /// </summary>
        public int cell_status { get; set; }
        /// <summary>
        /// rms货位状态：0-空闲，1-有四向车

        /// <summary>
        /// rms运行状态：0-空闲，n-有几辆四向车锁定
        /// </summary>
        public int run_status_rms { get; set; }



        public string GuidNew { get; set; }
        public string pallet_barcode { get; set; }
    }


}
