using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public sealed class T_INF_INPUT : IEntity
    {
        /// <summary>
        /// 自增主键
        /// </summary>
        [Identifier(true)]
        public int INPUT_ID { get; set; }

        /// <summary>
        /// 输入时间
        /// </summary>
        public DateTime INPUT_TIME { get; set; }

        /// <summary>
        /// 超时时间（毫秒）
        /// </summary>
        public int? INPUT_TIMEOUT { get; set; }

        /// <summary>
        /// 输入源
        /// </summary>
        public string INPUT_SOURCE { get; set; }

        /// <summary>
        /// 功能描述
        /// </summary>
        public string INPUT_FUNC { get; set; }

        /// <summary>
        /// 唯一标识
        /// </summary>
        public string INPUT_UNIQUE { get; set; }

        /// <summary>
        /// 关键数据
        /// </summary>
        public string INPUT_DATA { get; set; }

        /// <summary>
        /// 报文
        /// </summary>
        public string INPUT_MSG { get; set; }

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
