using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核场地运行态（每场地一行，写权令牌）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class site_runtime : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 当前写权实例
        /// </summary>
        public string writer_instance_id { get; set; }

        /// <summary>
        /// 写权令牌（取写权原子加一，内核写事务都校验）
        /// </summary>
        public long fencing_token { get; set; }

        /// <summary>
        /// 写权心跳（UTC）
        /// </summary>
        public DateTime writer_heartbeat_utc { get; set; }

        /// <summary>
        /// 人工暂停
        /// </summary>
        public bool paused { get; set; }

        /// <summary>
        /// 暂停原因
        /// </summary>
        public string pause_reason { get; set; }

        /// <summary>
        /// 暂停操作号
        /// </summary>
        public Guid? pause_op_id { get; set; }

        /// <summary>
        /// 运行态 Recovering/Running/Paused
        /// </summary>
        public string run_state { get; set; }

        /// <summary>
        /// 当前地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 当前配置版本
        /// </summary>
        public long config_version { get; set; }

        /// <summary>
        /// 当前启动纪元
        /// </summary>
        public long active_epoch_id { get; set; }

        /// <summary>
        /// 并发版本
        /// </summary>
        public long version { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }

    }
}
