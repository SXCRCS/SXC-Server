using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核审计（只追加）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class kernel_audit : IEntity
    {
        /// <summary>
        /// 主键
        /// </summary>
        [Identifier]
        public Guid audit_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 操作号
        /// </summary>
        public Guid operation_id { get; set; }

        /// <summary>
        /// 人工操作号
        /// </summary>
        public long? user_op_id { get; set; }

        /// <summary>
        /// 操作者
        /// </summary>
        public string actor { get; set; }

        /// <summary>
        /// 审计种类
        /// </summary>
        public string kind { get; set; }

        /// <summary>
        /// 变化前 JSON
        /// </summary>
        public string before_json { get; set; }

        /// <summary>
        /// 变化后 JSON
        /// </summary>
        public string after_json { get; set; }

        /// <summary>
        /// 时间（UTC）
        /// </summary>
        public DateTime at_utc { get; set; }

    }
}
