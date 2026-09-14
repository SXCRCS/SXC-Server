using System;

namespace Kean.Infrastructure.Database.Repository.Wms.Entities
{
    public class V_IO_CONTROL_HIS : IEntity
    {
        [Identifier(true)]
        public int CONTROL_ID { get; set; }

        public string MANAGE_ID { get; set; }

        public string STOCK_BARCODE { get; set; }

        public int? CONTROL_TASK_TYPE { get; set; }

        public string CONTROL_TASK_LEVEL { get; set; }

        public string START_DEVICE_CODE { get; set; }

        public string END_DEVICE_CODE { get; set; }

        public int? CONTROL_STATUS { get; set; }

        public string ERROR_TEXT { get; set; }

        public DateTime? CONTROL_BEGIN_TIME { get; set; }

        public DateTime? CONTROL_END_TIME { get; set; }

        public string CONTROL_REMARK { get; set; }
        public string INTERFACE1 { get; set; }

        /// <summary>
        /// 物料编码  
        /// Update KUn 3.0 
        /// 安迈
        /// </summary>
        public string GOODS_BARCODE { get; set; }

        /// <summary>
        /// 批次号
        /// Update KUn 3.0
        /// 安迈
        /// </summary>
        public string CONTROL_BATCH { get; set; }

        /// <summary>
        /// 物料名称
        /// </summary>
        public string MATERIALNAME { get; set; }


        public string INTERFACE2 { get; set; }
    }
}
