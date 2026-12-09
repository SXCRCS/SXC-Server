using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核路线（不可变执行产物，不存拍窗）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class route : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 路线号
        /// </summary>
        [Identifier]
        public string route_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 配置版本
        /// </summary>
        public long config_version { get; set; }

        /// <summary>
        /// 车型
        /// </summary>
        public string model_id { get; set; }

        /// <summary>
        /// 车型版本
        /// </summary>
        public long model_version { get; set; }

        /// <summary>
        /// 请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 作业号
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 认领版本
        /// </summary>
        public long? claim_version { get; set; }

        /// <summary>
        /// 作业定序键版本（NULL=无作业上下文）
        /// </summary>
        public long? job_key_version { get; set; }

        /// <summary>
        /// 用途
        /// </summary>
        public string purpose { get; set; }

        /// <summary>
        /// 可中止授权
        /// </summary>
        public bool abortable { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int priority { get; set; }

        /// <summary>
        /// 定序时间（UTC）
        /// </summary>
        public DateTime order_time_utc { get; set; }

        /// <summary>
        /// 首次提交（UTC）
        /// </summary>
        public DateTime first_submitted_at_utc { get; set; }

        /// <summary>
        /// 末步下标
        /// </summary>
        public int last_step { get; set; }

        /// <summary>
        /// 计划总时长（秒）
        /// </summary>
        public double total_duration_seconds { get; set; }

        /// <summary>
        /// 搜索代价
        /// </summary>
        public double total_cost { get; set; }

        /// <summary>
        /// 原作业目标：层
        /// </summary>
        public int original_goal_layer { get; set; }

        /// <summary>
        /// 原作业目标：格
        /// </summary>
        public int original_goal_cell_idx { get; set; }

        /// <summary>
        /// 所在写组提交版本
        /// </summary>
        public long commit_version { get; set; }

        /// <summary>
        /// 临时退让续程链号
        /// </summary>
        public string continuation_id { get; set; }

        /// <summary>
        /// 步序内容 SHA-256
        /// </summary>
        public byte[] payload_hash { get; set; }

        /// <summary>
        /// 创建时间（UTC）
        /// </summary>
        public DateTime created_at_utc { get; set; }

    }
}
