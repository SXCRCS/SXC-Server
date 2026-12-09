using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核资源账本
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class lease : IEntity
    {
        /// <summary>
        /// 主键
        /// </summary>
        [Identifier]
        public Guid lease_id { get; set; }

        /// <summary>
        /// 场地
        /// </summary>
        public string site_id { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        public long build_id { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        public int layer { get; set; }

        /// <summary>
        /// 0=Cell/1=Lift/3=ChargingPoint/4=Lane
        /// </summary>
        public byte resource_kind { get; set; }

        /// <summary>
        /// Cell 为格号，其余为资源编码
        /// </summary>
        public int resource_id { get; set; }

        /// <summary>
        /// 持有车（人工隔离 -1）
        /// </summary>
        public int owner_rms { get; set; }

        /// <summary>
        /// 巷道方向
        /// </summary>
        public byte direction_mask { get; set; }

        /// <summary>
        /// 0=Held/1=Quarantined/2=Released
        /// </summary>
        public byte status { get; set; }

        /// <summary>
        /// 申请时间（UTC）
        /// </summary>
        public DateTime acquired_at_utc { get; set; }

        /// <summary>
        /// 释放时间（UTC）
        /// </summary>
        public DateTime? released_at_utc { get; set; }

        /// <summary>
        /// 申请 / 隔离原因
        /// </summary>
        public string reason { get; set; }

        /// <summary>
        /// 释放原因
        /// </summary>
        public string release_reason { get; set; }

        /// <summary>
        /// 释放操作号
        /// </summary>
        public Guid? release_op_id { get; set; }

        /// <summary>
        /// 申请时的路线号
        /// </summary>
        public string route_id { get; set; }

        /// <summary>
        /// 申请时的步号
        /// </summary>
        public int step { get; set; }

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
