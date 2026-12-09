using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核路线逐步内容
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class route_step : IEntity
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
        /// 步号（下标）
        /// </summary>
        [Identifier]
        public int step { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        public int layer { get; set; }

        /// <summary>
        /// 格
        /// </summary>
        public int cell_idx { get; set; }

        /// <summary>
        /// 轴
        /// </summary>
        public byte axis { get; set; }

        /// <summary>
        /// 动作（第 0 步为空）
        /// </summary>
        public byte? move_kind { get; set; }

        /// <summary>
        /// 动作起始轴
        /// </summary>
        public byte? from_axis { get; set; }

        /// <summary>
        /// 动作结束轴
        /// </summary>
        public byte? to_axis { get; set; }

        /// <summary>
        /// 动作起始高度
        /// </summary>
        public byte? from_height { get; set; }

        /// <summary>
        /// 动作结束高度
        /// </summary>
        public byte? to_height { get; set; }

        /// <summary>
        /// 动作起始载货
        /// </summary>
        public byte? from_load { get; set; }

        /// <summary>
        /// 动作结束载货
        /// </summary>
        public byte? to_load { get; set; }

        /// <summary>
        /// 动作结束停稳
        /// </summary>
        public bool stop_at_end { get; set; }

        /// <summary>
        /// 合法停点
        /// </summary>
        public bool legal_stop { get; set; }

        /// <summary>
        /// 本步动作占格 JSON
        /// </summary>
        public string footprint_json { get; set; }

        /// <summary>
        /// 本步资源需求 JSON
        /// </summary>
        public string resource_needs_json { get; set; }

        /// <summary>
        /// 动作固定耗时（秒，换层用；shk：v0.5 补列，Version_002）【迁移方案§2.3.10】
        /// </summary>
        public double? fixed_sec { get; set; }

    }
}
