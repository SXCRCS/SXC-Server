using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核巷道
    /// shk：调度内核线 C 实体（类名 = 表名；列按 v0.4 §3.6 + v0.5 扩展）【迁移方案§2.3.9】
    /// </summary>
    public class lane : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        [Identifier]
        public long build_id { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        [Identifier]
        public int layer { get; set; }

        /// <summary>
        /// 巷道号
        /// </summary>
        [Identifier]
        public int lane_id { get; set; }

        /// <summary>
        /// 轴
        /// </summary>
        public byte axis { get; set; }

        /// <summary>
        /// 允许方向
        /// </summary>
        public byte allowed_directions { get; set; }

        /// <summary>
        /// 尽头巷道
        /// </summary>
        public bool dead_end { get; set; }

    }
}
