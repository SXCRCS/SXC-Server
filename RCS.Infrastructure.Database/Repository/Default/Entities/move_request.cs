using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核自动业务请求（线 E 写入）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class move_request : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 请求号
        /// </summary>
        [Identifier]
        public string request_id { get; set; }

        /// <summary>
        /// 作业号（shk：【P0-A】可空：人工 / 避让等无认领的请求不带作业号）
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 认领版本（shk：【P0-A】可空，无认领的请求为空）
        /// </summary>
        public long? claim_version { get; set; }

        /// <summary>
        /// 移动段
        /// </summary>
        public int segment { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// 业务用途
        /// </summary>
        public string purpose { get; set; }

        /// <summary>
        /// 可中止授权
        /// </summary>
        public bool abortable { get; set; }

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
        /// 期望地图版本
        /// </summary>
        public long expected_build_id { get; set; }

        /// <summary>
        /// 期望配置版本
        /// </summary>
        public long expected_config_version { get; set; }

        /// <summary>
        /// 期望车辆代次
        /// </summary>
        public long expected_vehicle_generation { get; set; }

        /// <summary>
        /// 剩余移动 / 取放上下文 JSON
        /// </summary>
        public string remaining_intent_json { get; set; }

        /// <summary>
        /// 规范化业务载荷 JSON
        /// </summary>
        public string payload_json { get; set; }

        /// <summary>
        /// 载荷哈希
        /// </summary>
        public byte[] payload_hash { get; set; }

        /// <summary>
        /// Queued/Accepted/Completed/Rejected/Cancelled
        /// </summary>
        public string state { get; set; }

        /// <summary>
        /// 拒绝原因（shk：【P0-A】加宽到 400，存请求被拒 / 结束的原因文本）
        /// </summary>
        public string reject_reason { get; set; }

        /// <summary>
        /// 当前路线
        /// </summary>
        public string current_route_id { get; set; }

        /// <summary>
        /// 提交时间（UTC）
        /// </summary>
        public DateTime submitted_at_utc { get; set; }

        /// <summary>
        /// 排队期限（UTC）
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

        /// <summary>
        /// shk：【P0-A】结局（请求唯一出口结束后才有）
        /// </summary>
        public string outcome { get; set; }

        /// <summary>
        /// shk：【P0-A】是否已请求取消
        /// </summary>
        public bool cancel_requested { get; set; }

        /// <summary>
        /// shk：【P0-A】结局说明
        /// </summary>
        public string detail { get; set; }

    }
}
