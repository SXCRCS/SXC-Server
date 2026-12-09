using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 人工操作授权 / 请求记录
    /// shk：调度内核线 E 实体（类名 = 表名，与现有实体同风格；列按 Version_003 脚本）【迁移方案§2.3.12 E-2】
    /// </summary>
    public class wcs_user_op : IEntity
    {
        /// <summary>
        /// 操作序号
        /// </summary>
        [Identifier(true)]
        public long op_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 操作号
        /// </summary>
        public Guid operation_id { get; set; }

        /// <summary>
        /// 操作类型
        /// </summary>
        public string op_type { get; set; }

        /// <summary>
        /// 目标类型
        /// </summary>
        public string target_type { get; set; }

        /// <summary>
        /// 目标号
        /// </summary>
        public string target_id { get; set; }

        /// <summary>
        /// 操作人
        /// </summary>
        public string operator_id { get; set; }

        /// <summary>
        /// 原因
        /// </summary>
        public string reason { get; set; }

        /// <summary>
        /// 证据 JSON
        /// </summary>
        public string evidence_json { get; set; }

        /// <summary>
        /// 授权状态
        /// </summary>
        public string authorization_state { get; set; }

        /// <summary>
        /// 请求时间（UTC）
        /// </summary>
        public DateTime requested_at_utc { get; set; }

        /// <summary>
        /// 版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }
}
