using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核告警
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class vehicle_alarm : IEntity
    {
        /// <summary>
        /// 主键
        /// </summary>
        [Identifier]
        public Guid alarm_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int? rms_id { get; set; }

        /// <summary>
        /// 级别
        /// </summary>
        public string level { get; set; }

        /// <summary>
        /// 类别
        /// </summary>
        public string kind { get; set; }

        /// <summary>
        /// 说明
        /// </summary>
        public string message { get; set; }

        /// <summary>
        /// 稳定告警标识（如 kernel.alarm.vehicle_offline、vehicle.fault.send_unknown；前端多语言键）
        /// </summary>
        public string code { get; set; }

        /// <summary>
        /// 结构化参数（JSON）
        /// </summary>
        public string params_json { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        public int? layer { get; set; }

        /// <summary>
        /// 格
        /// </summary>
        public int? cell_idx { get; set; }

        /// <summary>
        /// 报警时所在格码
        /// </summary>
        public string cell_code { get; set; }

        /// <summary>
        /// 报警时车体朝向所在轴（Main / Cross）
        /// </summary>
        public string axis { get; set; }

        /// <summary>
        /// 报警时正在执行的车任务号（rms_tasks.Task_no）
        /// </summary>
        public long? task_no { get; set; }

        /// <summary>
        /// 该任务的托盘条码
        /// </summary>
        public string barcode { get; set; }

        /// <summary>
        /// 路线号
        /// </summary>
        public string route_id { get; set; }

        /// <summary>
        /// 时间（UTC）
        /// </summary>
        public DateTime at_utc { get; set; }

        /// <summary>
        /// 确认人
        /// </summary>
        public string ack_by { get; set; }

        /// <summary>
        /// 确认时间（UTC）
        /// </summary>
        public DateTime? ack_at_utc { get; set; }

        /// <summary>
        /// 清除时间（UTC）
        /// </summary>
        public DateTime? cleared_at_utc { get; set; }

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
