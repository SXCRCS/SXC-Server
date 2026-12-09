using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核区域限额
    /// shk：调度内核线 C 实体（类名 = 表名；列按 v0.4 §3.6 + v0.5 扩展）【迁移方案§2.3.9】
    /// </summary>
    public class zone : IEntity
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
        /// 区域号
        /// </summary>
        [Identifier]
        public int zone_id { get; set; }

        /// <summary>
        /// 容量
        /// </summary>
        public int capacity { get; set; }

        /// <summary>
        /// 名称
        /// </summary>
        public string name { get; set; }

    }
}
