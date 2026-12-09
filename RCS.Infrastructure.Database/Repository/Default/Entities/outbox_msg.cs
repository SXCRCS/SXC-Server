using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 业务事件出箱
    /// shk：调度内核线 E 实体（类名 = 表名，与现有实体同风格；列按 Version_003 脚本）【迁移方案§2.3.12 E-2】
    /// </summary>
    public class outbox_msg : IEntity
    {
        /// <summary>
        /// 出箱号
        /// </summary>
        [Identifier]
        public Guid outbox_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 聚合类型
        /// </summary>
        public string aggregate_type { get; set; }

        /// <summary>
        /// 聚合号
        /// </summary>
        public string aggregate_id { get; set; }

        /// <summary>
        /// 事件类型
        /// </summary>
        public string event_type { get; set; }

        /// <summary>
        /// 事件内容 JSON
        /// </summary>
        public string payload_json { get; set; }

        /// <summary>
        /// 出箱顺序号
        /// </summary>
        public long seq { get; set; }

        /// <summary>
        /// 创建时间（UTC）
        /// </summary>
        public DateTime created_at_utc { get; set; }

        /// <summary>
        /// 已消费时刻（UTC）
        /// </summary>
        public DateTime? published_at_utc { get; set; }

        /// <summary>
        /// 下次重试（UTC）
        /// </summary>
        public DateTime? next_retry_utc { get; set; }

        /// <summary>
        /// 重试次数
        /// </summary>
        public int retry_count { get; set; }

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
