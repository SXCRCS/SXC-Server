using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核作业库真源（一个作业一行）
    /// shk：调度内核线 E 实体（类名 = 表名，与现有实体同风格；列按 Version_003 脚本）【迁移方案§2.3.12 E-2】
    /// </summary>
    public class kernel_job : IEntity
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
        /// 作业种类
        /// </summary>
        public string kind { get; set; }

        /// <summary>
        /// 作业状态
        /// </summary>
        public string status { get; set; }

        /// <summary>
        /// 活动认领
        /// </summary>
        public bool active { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int priority { get; set; }

        /// <summary>
        /// 下单时间（UTC）
        /// </summary>
        public DateTime order_time_utc { get; set; }

        /// <summary>
        /// 取货层
        /// </summary>
        public int pickup_layer { get; set; }

        /// <summary>
        /// 取货格（本层格号）
        /// </summary>
        public int pickup_cell_idx { get; set; }

        /// <summary>
        /// 取货允许轴
        /// </summary>
        public string pickup_axes { get; set; }

        /// <summary>
        /// 放货层
        /// </summary>
        public int dropoff_layer { get; set; }

        /// <summary>
        /// 放货格（本层格号）
        /// </summary>
        public int dropoff_cell_idx { get; set; }

        /// <summary>
        /// 放货允许轴
        /// </summary>
        public string dropoff_axes { get; set; }

        /// <summary>
        /// 车型要求 JSON
        /// </summary>
        public string requirement_json { get; set; }

        /// <summary>
        /// 服务点
        /// </summary>
        public string service_point_key { get; set; }

        /// <summary>
        /// 口
        /// </summary>
        public string port_key { get; set; }

        /// <summary>
        /// 巷道 JSON
        /// </summary>
        public string lane_json { get; set; }

        /// <summary>
        /// 充电位
        /// </summary>
        public string charger_code { get; set; }

        /// <summary>
        /// 可安全中止
        /// </summary>
        public bool abortable { get; set; }

        /// <summary>
        /// 业务前置条件满足
        /// </summary>
        public bool preconditions_met { get; set; }

        /// <summary>
        /// 业务期限（UTC）
        /// </summary>
        public DateTime? deadline_utc { get; set; }

        /// <summary>
        /// 作业版本
        /// </summary>
        public long job_version { get; set; }

        /// <summary>
        /// 认领版本
        /// </summary>
        public long claim_version { get; set; }

        /// <summary>
        /// 当前段
        /// </summary>
        public int segment { get; set; }

        /// <summary>
        /// 认领车号
        /// </summary>
        public int? claimed_by { get; set; }

        /// <summary>
        /// 当前段请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 进入当前状态时刻（UTC）
        /// </summary>
        public DateTime? status_since_utc { get; set; }

        /// <summary>
        /// 排队起始（UTC）
        /// </summary>
        public DateTime? queued_since_utc { get; set; }

        /// <summary>
        /// 结果未知起始（UTC）
        /// </summary>
        public DateTime? unknown_since_utc { get; set; }

        /// <summary>
        /// 请求丢失起始（UTC）
        /// </summary>
        public DateTime? lost_since_utc { get; set; }

        /// <summary>
        /// 创建时间（UTC）
        /// </summary>
        public DateTime created_at_utc { get; set; }

        /// <summary>
        /// 更新时间（UTC）
        /// </summary>
        public DateTime updated_at_utc { get; set; }
    }
}
