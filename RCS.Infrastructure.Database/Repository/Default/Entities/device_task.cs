using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核设备任务（同车最多一条 active）
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class device_task : IEntity
    {
        /// <summary>
        /// 任务号
        /// </summary>
        [Identifier]
        public long task_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int rms_id { get; set; }

        /// <summary>
        /// 路线号
        /// </summary>
        public string route_id { get; set; }

        /// <summary>
        /// 本路线内第几条任务
        /// </summary>
        public int seq { get; set; }

        /// <summary>
        /// Straight/Wait/InPlace/PickUp/DropOff
        /// </summary>
        public string kind { get; set; }

        /// <summary>
        /// 起点步号
        /// </summary>
        public int from_step { get; set; }

        /// <summary>
        /// 终点步号（含）
        /// </summary>
        public int to_step { get; set; }

        /// <summary>
        /// 起点层
        /// </summary>
        public int from_layer { get; set; }

        /// <summary>
        /// 起点格
        /// </summary>
        public int from_cell_idx { get; set; }

        /// <summary>
        /// 终点层
        /// </summary>
        public int to_layer { get; set; }

        /// <summary>
        /// 终点格
        /// </summary>
        public int to_cell_idx { get; set; }

        /// <summary>
        /// 行驶轴
        /// </summary>
        public byte axis { get; set; }

        /// <summary>
        /// Sent/Completed/Cancelled
        /// </summary>
        public string state { get; set; }

        /// <summary>
        /// 未结束
        /// </summary>
        public bool active { get; set; }

        /// <summary>
        /// 下发命令幂等号
        /// </summary>
        public string wire_command_id { get; set; }

        /// <summary>
        /// 规范化命令 JSON
        /// </summary>
        public string command_payload_json { get; set; }

        /// <summary>
        /// 命令哈希
        /// </summary>
        public byte[] payload_hash { get; set; }

        /// <summary>
        /// 适配器代次
        /// </summary>
        public long adapter_generation { get; set; }

        /// <summary>
        /// 创建时间（UTC）
        /// </summary>
        public DateTime created_at_utc { get; set; }

        /// <summary>
        /// 所属作业（下发时车认领的作业；人工移车等没有作业的为空）
        /// </summary>
        public string job_id { get; set; }

        /// <summary>
        /// 车确认接收、开始执行的时间（UTC）
        /// </summary>
        public DateTime? started_at_utc { get; set; }

        /// <summary>
        /// 结束时间（UTC）
        /// </summary>
        public DateTime? finished_at_utc { get; set; }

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
