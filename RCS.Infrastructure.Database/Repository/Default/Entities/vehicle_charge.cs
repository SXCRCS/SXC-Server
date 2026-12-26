using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 充电记录：每次充电一行
    /// </summary>
    public class vehicle_charge : IEntity
    {
        [Identifier(true)]
        public long charge_id { get; set; }
        public string site_id { get; set; }
        public string job_id { get; set; }
        public int rms_id { get; set; }
        public string charger_code { get; set; }
        public DateTime start_utc { get; set; }
        public DateTime? end_utc { get; set; }
        public int? start_soc { get; set; }
        public int? end_soc { get; set; }
        /// <summary>正常充完；被叫走、换桩、人工结束、取消、自己开走的是 false</summary>
        public bool finished { get; set; }
    }
}
