using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核发布的地图格（按 build_id）
    /// shk：调度内核线 C 实体（类名 = 表名；列按 v0.4 §3.6 + v0.5 扩展）【迁移方案§2.3.9】
    /// </summary>
    public class cell : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 地图版本
        /// </summary>
        [Identifier]
        public long build_id { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        [Identifier]
        public int layer { get; set; }

        /// <summary>
        /// 本层格号
        /// </summary>
        [Identifier]
        public int cell_idx { get; set; }

        /// <summary>
        /// X（从 0 起）
        /// </summary>
        public int x { get; set; }

        /// <summary>
        /// Y（从 0 起）
        /// </summary>
        public int y { get; set; }

        /// <summary>
        /// 格码
        /// </summary>
        public string cell_code { get; set; }

        /// <summary>
        /// 格类型
        /// </summary>
        public byte cell_type { get; set; }

        /// <summary>
        /// 默认轴
        /// </summary>
        public byte? default_axis { get; set; }

        /// <summary>
        /// 稀缺度权重
        /// </summary>
        public double scarcity_weight { get; set; }

        /// <summary>
        /// 禁停格
        /// </summary>
        public bool no_stop { get; set; }

        /// <summary>
        /// 关键格
        /// </summary>
        public bool key_cell { get; set; }

        /// <summary>
        /// 分组码
        /// </summary>
        public string group_code { get; set; }

        /// <summary>
        /// 载货禁入
        /// </summary>
        public bool loaded_no_entry { get; set; }

        /// <summary>
        /// 载货禁停
        /// </summary>
        public bool loaded_no_stop { get; set; }

        /// <summary>
        /// 允许出边掩码（1=R, 2=L, 4=U, 8=D, 15=All）
        /// </summary>
        public byte allowed_out { get; set; } = 15;

        /// <summary>
        /// 空载禁入
        /// </summary>
        public bool empty_no_entry { get; set; }

    }
}
