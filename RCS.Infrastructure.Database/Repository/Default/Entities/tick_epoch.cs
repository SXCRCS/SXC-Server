using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核启动审计（只追加）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class tick_epoch : IEntity
    {
        /// <summary>
        /// 自增主键
        /// </summary>
        [Identifier(true)]
        public long epoch_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 写权实例
        /// </summary>
        public string writer_instance_id { get; set; }

        /// <summary>
        /// 本次启动取得的写权令牌
        /// </summary>
        public long fencing_token { get; set; }

        /// <summary>
        /// 启动时间（UTC）
        /// </summary>
        public DateTime startup_utc { get; set; }

        /// <summary>
        /// 结束时间（UTC）
        /// </summary>
        public DateTime? ended_at_utc { get; set; }

        /// <summary>
        /// 拍长（毫秒）
        /// </summary>
        public decimal tick_ms { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 配置版本
        /// </summary>
        public long config_version { get; set; }

        /// <summary>
        /// 说明
        /// </summary>
        public string note { get; set; }

    }
}
