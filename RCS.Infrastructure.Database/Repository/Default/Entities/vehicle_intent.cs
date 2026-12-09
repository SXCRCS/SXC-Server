using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核排队与续程意图（每车每种类一个 Active 槽）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class vehicle_intent : IEntity
    {
        /// <summary>
        /// 主键
        /// </summary>
        [Identifier]
        public Guid intent_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// Pending/Continuation
        /// </summary>
        public string intent_kind { get; set; }

        /// <summary>
        /// Active/Consumed/Cancelled
        /// </summary>
        public string state { get; set; }

        /// <summary>
        /// 目标层
        /// </summary>
        public int goal_layer { get; set; }

        /// <summary>
        /// 目标格
        /// </summary>
        public int goal_cell_idx { get; set; }

        /// <summary>
        /// 目标姿态
        /// </summary>
        public byte? goal_axis { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int priority { get; set; }

        /// <summary>
        /// 定序时间（UTC）
        /// </summary>
        public DateTime order_time_utc { get; set; }

        /// <summary>
        /// 作业号
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 认领版本
        /// </summary>
        public long? claim_version { get; set; }

        /// <summary>
        /// 定序键版本
        /// </summary>
        public long job_key_version { get; set; }

        /// <summary>
        /// 临时退让路线
        /// </summary>
        public string temp_route_id { get; set; }

        /// <summary>
        /// 排队上次失败原因
        /// </summary>
        public string reason { get; set; }

        /// <summary>
        /// 排队重试成功后提交的路线用途
        /// </summary>
        public string purpose { get; set; }

        /// <summary>
        /// 定时重试次数
        /// </summary>
        public int timer_retries { get; set; }

        /// <summary>
        /// 已置待人工
        /// </summary>
        public bool manual_required { get; set; }

        /// <summary>
        /// 续程链号
        /// </summary>
        public string continuation_id { get; set; }

        /// <summary>
        /// 首次具备续程资格时刻（UTC）
        /// </summary>
        public DateTime? eligible_since_utc { get; set; }

        /// <summary>
        /// 排队请求被接受时刻（UTC）
        /// </summary>
        public DateTime? accepted_at_utc { get; set; }

        /// <summary>
        /// 提交时间（UTC）
        /// </summary>
        public DateTime submitted_at_utc { get; set; }

        /// <summary>
        /// 续程临时退让全程期限（UTC）
        /// </summary>
        public DateTime? queue_deadline_utc { get; set; }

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
