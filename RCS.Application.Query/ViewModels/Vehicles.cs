using Kean.Infrastructure.Database;
using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 设备信息视图
    /// </summary>
    public sealed class Vehicles
    {
   
        public int rmsId { get; set; }


        /// <summary>
        /// 四向车坐标
        /// </summary>
        public string currentCell { get; set; }

        public string realCell { get; set; }

        public int? Auto { get; set; }

        public int? handStatus { get; set; }

        public int? Battey { get; set; }

        public int? Batteing { get; set; }

        public string? rmsIp { get; set; }

        public int? Port { get; set; }

     
        public int? rmsStatus { get; set; }
   
        public int? currentLayer { get; set; }
  
        public int? Connected { get; set; }

        public int? taskNo { get; set; }
    }
}
