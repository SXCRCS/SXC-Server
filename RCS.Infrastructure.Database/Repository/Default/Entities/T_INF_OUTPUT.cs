using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public sealed class T_INF_OUTPUT : IEntity
    {
        /// <summary>
        /// 自增主键
        /// </summary>
        [Identifier(true)]
        public int OUTPUT_ID { get; set; }

        /// <summary>
        /// 输出时间
        /// </summary>
        public DateTime OUTPUT_TIME { get; set; }

        /// <summary>
        /// 超时时间（毫秒）
        /// </summary>
        public int? OUTPUT_TIMEOUT { get; set; }

        /// <summary>
        /// 输出目标
        /// </summary>
        public string OUTPUT_TARGET { get; set; }

        /// <summary>
        /// 功能描述
        /// </summary>
        public string OUTPUT_FUNC { get; set; }

        /// <summary>
        /// 唯一标识
        /// </summary>
        public string OUTPUT_UNIQUE { get; set; }

        /// <summary>
        /// 关键数据
        /// </summary>
        public string OUTPUT_DATA { get; set; }

        /// <summary>
        /// 报文
        /// </summary>
        public string OUTPUT_MSG { get; set; }

        /// <summary>
        /// 执行计数
        /// </summary>
        public int EXEC_COUNT { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime CREATE_TIME { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime UPDATE_TIME { get; set; }
    }
}
