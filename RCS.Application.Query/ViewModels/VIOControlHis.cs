using Kean.Infrastructure.Database;
using System;

namespace Kean.Application.Query.ViewModels
{
    /// <summary>
    /// 设备信息视图
    /// </summary>
    public sealed class VIOControlHis
    {
        [Identifier(true)]
        public int controlID { get; set; }

        //public int? groupId { get; set; }

        public string barcode { get; set; }

        public int? type { get; set; }

        public string taskLevel { get; set; }

        public string startCode { get; set; }

        public string endCode { get; set; }

        public int? status { get; set; }

        public string errorText { get; set; }

        public DateTime? beginTime { get; set; }

        public DateTime? endTime { get; set; }

        public string remark { get; set; }

        public string interface1 { get; set; }
       

        /// <summary>
        /// 物料编码  
        /// Update KUn 3.0 
        /// 安迈
        /// </summary>
        public string goodsBrarcode { get; set; }

        /// <summary>
        /// 批次号
        /// Update KUn 3.0
        /// 安迈
        /// </summary>
        public string controlBatch { get; set; }

        /// <summary>
        /// 物料名称
        /// </summary>
        public string materialName { get; set; }


        public string interface2 { get; set; }
    }
}
