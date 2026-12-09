using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    /// <summary>
    /// 调度内核安全写操作回执
    /// shk：调度内核线 B 实体（类名 = 表名，与现有实体同风格；列按《数据库设计-表结构-v0.5》）【迁移方案§2.3.4】
    /// </summary>
    public class kernel_operation : IEntity
    {
        /// <summary>
        /// 场地
        /// </summary>
        [Identifier]
        public string site_id { get; set; }

        /// <summary>
        /// 操作号
        /// </summary>
        [Identifier]
        public Guid operation_id { get; set; }

        /// <summary>
        /// 操作种类
        /// </summary>
        public string operation_kind { get; set; }

        /// <summary>
        /// 车号
        /// </summary>
        public int? rms_id { get; set; }

        /// <summary>
        /// 请求号
        /// </summary>
        public string request_id { get; set; }

        /// <summary>
        /// 内容哈希（同号异内容拒绝）
        /// </summary>
        public byte[] payload_hash { get; set; }

        /// <summary>
        /// 结果 JSON
        /// </summary>
        public string result_json { get; set; }

        /// <summary>
        /// 提交版本
        /// </summary>
        public long? committed_version { get; set; }

        /// <summary>
        /// 时间（UTC）
        /// </summary>
        public DateTime at_utc { get; set; }

    }
}
