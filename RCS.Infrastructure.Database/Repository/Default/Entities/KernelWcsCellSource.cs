namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核读 WCS_CELL 用的只读实体（表名由 From&lt;KernelWcsCellSource&gt;("WCS_CELL") 指定）
    /// shk：只取构图 / 实测坐标需要的列，数值列全部可空；作用逻辑：公共实体 WCS_CELL 的 f_z / cell_type / x_seer 等为非空 int，
    /// shk：读 NULL 会变成 0，丢掉旧实现"坐标为空的格不入图、类型为空按停用格、实测坐标为空按 0"的语义，所以内核单独用可空实体读，不改公共实体【内核集成开发规格§1】
    /// </summary>
    public class KernelWcsCellSource : IEntity
    {
        /// <summary>
        /// 格码
        /// </summary>
        public string cell_code { get; set; }

        /// <summary>
        /// 层
        /// </summary>
        public int? f_z { get; set; }

        /// <summary>
        /// 排（X）
        /// </summary>
        public int? f_x { get; set; }

        /// <summary>
        /// 列（Y）
        /// </summary>
        public int? f_y { get; set; }

        /// <summary>
        /// 货位类型
        /// </summary>
        public int? cell_type { get; set; }

        /// <summary>
        /// 双叉 / 子轨标记
        /// </summary>
        public int? double_fork { get; set; }

        /// <summary>
        /// 方向码
        /// </summary>
        public string GroupDirection { get; set; }

        /// <summary>
        /// 组
        /// </summary>
        public string group_cell { get; set; }

        /// <summary>
        /// 实测 X（毫米）
        /// </summary>
        public int? x_seer { get; set; }

        /// <summary>
        /// 实测 Y（毫米）
        /// </summary>
        public int? y_seer { get; set; }

        /// <summary>
        /// 删除标记
        /// </summary>
        public bool? is_delete { get; set; }

        /// <summary>
        /// 货位状态（1 = 有货）
        /// </summary>
        public int? cell_status { get; set; }

        /// <summary>
        /// RMS 格码
        /// </summary>
        public string cell_code_rms { get; set; }
    }
}
