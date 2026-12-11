using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 认领关闭 fence
    /// shk：【P0-A】认领关闭后到达的该认领版本的任何段一律拒绝；只增不删，主键 site_id + job_id + claim_version（类名 = 表名，与现有实体同风格）
    /// </summary>
    public class claim_fence : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 作业号
        /// </summary>
        [Identifier]
        public string job_id { get; set; }

        /// <summary>
        /// 认领版本
        /// </summary>
        [Identifier]
        public long claim_version { get; set; }

        /// <summary>
        /// 关闭时间（UTC）
        /// </summary>
        public DateTime closed_at_utc { get; set; }
    }
}
