using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 业务单追溯：扫码时间、WMS 接收时间
    /// </summary>
    public class business_flow_trace : IEntity
    {
        [Identifier]
        public int control_id { get; set; }
        public int? task_kind { get; set; }
        public string barcode { get; set; }
        public string manage_id { get; set; }
        public DateTime? plc_scan_at_local { get; set; }
        public string plc_scan_device { get; set; }
        public DateTime? wms_received_at_local { get; set; }
        public DateTime created_at_utc { get; set; }
        public DateTime updated_at_utc { get; set; }
    }
}
