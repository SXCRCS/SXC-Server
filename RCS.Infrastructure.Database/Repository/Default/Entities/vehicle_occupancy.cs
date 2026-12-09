using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 车辆占用投影
    /// shk：调度内核线 E 实体（类名 = 表名，与现有实体同风格；列按 Version_003 脚本）【迁移方案§2.3.12 E-2】
    /// </summary>
    public class vehicle_occupancy : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        [Identifier]
        public int layer { get; set; }

        /// <summary>
        /// 本层格号
        /// </summary>
        [Identifier]
        public int cell_idx { get; set; }

        /// <summary>
        /// 占用车号
        /// </summary>
        [Identifier]
        public int owner_rms { get; set; }

        /// <summary>
        /// 来源
        /// </summary>
        [Identifier]
        public string source { get; set; }

        /// <summary>
        /// 来源引用
        /// </summary>
        [Identifier]
        public string source_ref { get; set; }

        /// <summary>
        /// 来源版本
        /// </summary>
        public long source_version { get; set; }

        /// <summary>
        /// 投影时刻（UTC）
        /// </summary>
        public DateTime projected_at_utc { get; set; }
    }
}
