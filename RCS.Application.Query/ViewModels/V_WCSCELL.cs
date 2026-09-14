using Kean.Infrastructure.Database;
using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 设备信息视图
    /// </summary>
    public sealed class V_WCSCELL
    {
        /// <summary>
        /// 主键ID
        /// </summary>
        [Identifier(true)]
        public long cellId { get; set; }


        /// WCS货位编码
        /// </summary>
        public string cellCode { get; set; }


        /// <summary>
        /// WMS货位编码
        /// </summary>
        public string cellCodeWms { get; set; }

        /// <summary>
        /// rms货位编码（坐标）对应rms的排列层
        /// </summary>
        public string cellCodeRms { get; set; }

        /// <summary>
        /// X偏移量
        /// </summary>
        public int xSeer { get; set; }

        /// <summary>
        /// Y偏移量
        /// </summary>
        public int ySeer { get; set; }

        /// <summary>
        /// 货位类型:1-货位，10-道路，-1-柱子
        /// </summary>
        public int cellType { get; set; }

        /// <summary>
        /// wcs货位状态：0-空闲，1-有货
        /// </summary>
        public int cellStatus { get; set; }
        /// <summary>
        /// rms货位状态：0-空闲，1-有四向车

        /// <summary>
        /// rms运行状态：0-空闲，n-有几辆四向车锁定
        /// </summary>
        public int runStatusRms { get; set; }



        public string GuidNew { get; set; }

        public string pallet_barcode { get; set; }
    }
}
