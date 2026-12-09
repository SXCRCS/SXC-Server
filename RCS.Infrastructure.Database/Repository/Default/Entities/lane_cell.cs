using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核巷道成员格
    /// shk：调度内核线 C 实体（类名 = 表名；列按 v0.4 §3.6 + v0.5 扩展）【迁移方案§2.3.9】
    /// </summary>
    public class lane_cell : IEntity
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
        /// 序号
        /// </summary>
        [Identifier]
        public int seq { get; set; }

        /// <summary>
        /// 本层格号
        /// </summary>
        public int cell_idx { get; set; }

    }
}
