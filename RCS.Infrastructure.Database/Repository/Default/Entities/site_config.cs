using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核场地配置发布记录（每次发布一行，不可变）
    /// shk：调度内核线 C 实体（类名 = 表名；列按 v0.4 §3.6 + v0.5 扩展）【迁移方案§2.3.9】
    /// </summary>
    public class site_config : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 配置版本
        /// </summary>
        [Identifier]
        public long config_version { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 配置结构版本
        /// </summary>
        public int schema_version { get; set; }

        /// <summary>
        /// 每层网格宽
        /// </summary>
        public int width { get; set; }

        /// <summary>
        /// 每层网格高
        /// </summary>
        public int height { get; set; }

        /// <summary>
        /// 拍长（毫秒）
        /// </summary>
        public decimal tick_ms { get; set; }

        /// <summary>
        /// 内核参数 JSON（固定是 {}，没人读；参数在 appsettings 的 Kernel 节配）
        /// </summary>
        public string kernel_params_json { get; set; }

        /// <summary>
        /// 避让参数 JSON（固定是 {}，没人读；参数在 appsettings 的 Kernel:Evasion 节配）
        /// </summary>
        public string evasion_params_json { get; set; }

        /// <summary>
        /// 层号列表 JSON
        /// </summary>
        public string layers_json { get; set; }

        /// <summary>
        /// 场地规则 JSON
        /// </summary>
        public string site_rules_json { get; set; }

        /// <summary>
        /// 发布内容哈希
        /// </summary>
        public byte[] content_hash { get; set; }

        /// <summary>
        /// 发布时间（UTC）
        /// </summary>
        public DateTime published_at_utc { get; set; }

        /// <summary>
        /// 发布者
        /// </summary>
        public string created_by { get; set; }

    }
}
