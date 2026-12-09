using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核资源定义
    /// shk：调度内核线 C 实体（类名 = 表名；列按 v0.4 §3.6 + v0.5 扩展）【迁移方案§2.3.9】
    /// </summary>
    public class resource_definition : IEntity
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
        /// 层（跨层提升机 -1）
        /// </summary>
        [Identifier]
        public int layer { get; set; }

        /// <summary>
        /// 资源编码
        /// </summary>
        [Identifier]
        public int resource_id { get; set; }

        /// <summary>
        /// 资源种类
        /// </summary>
        [Identifier]
        public byte resource_kind { get; set; }

        /// <summary>
        /// 名称
        /// </summary>
        public string name { get; set; }

        /// <summary>
        /// 策略
        /// </summary>
        public string policy { get; set; }

        /// <summary>
        /// 容量
        /// </summary>
        public int capacity { get; set; }

        /// <summary>
        /// 成员格 JSON
        /// </summary>
        public string cells_json { get; set; }

        /// <summary>
        /// 资源参数 JSON
        /// </summary>
        public string params_json { get; set; }

    }
}
