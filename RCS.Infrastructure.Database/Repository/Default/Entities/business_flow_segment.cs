using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 业务单的设备分段快照
    /// </summary>
    public class business_flow_segment : IEntity
    {
        [Identifier]
        public int control_id { get; set; }
        [Identifier]
        public int task_id { get; set; }
        public int task_order { get; set; }
        public string task_type { get; set; }
        public string start_device { get; set; }
        public string end_device { get; set; }
        public int task_number { get; set; }
        public string job_id { get; set; }
        public string status { get; set; }
        public DateTime? created_at_local { get; set; }
        public DateTime? started_at_local { get; set; }
        public DateTime? ended_at_local { get; set; }
        public DateTime updated_at_utc { get; set; }
    }
}
