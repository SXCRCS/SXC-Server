using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public sealed class T_INF_HIS : IEntity
    {
        /// <summary>
        /// 自增主键
        /// </summary>
        [Identifier(true)]
        public int INF_ID { get; set; }

        /// <summary>
        /// 类型
        /// </summary>
        public string INF_TYPE { get; set; }

        /// <summary>
        /// 作用域
        /// </summary>
        public string INF_SCOPE { get; set; }

        /// <summary>
        /// 功能描述
        /// </summary>
        public string INF_FUNC { get; set; }

        /// <summary>
        /// 唯一标识
        /// </summary>
        public string INF_UNIQUE { get; set; }

        /// <summary>
        /// 报文
        /// </summary>
        public string INF_MSG { get; set; }

        /// <summary>
        /// 接口时间
        /// </summary>
        public DateTime INF_TIME { get; set; }

        /// <summary>
        /// 记录时间
        /// </summary>
        public DateTime LOG_TIME { get; set; }

        /// <summary>
        /// 执行次数
        /// </summary>
        public int EXEC_INDEX { get; set; }

        /// <summary>
        /// 执行结果
        /// </summary>
        public bool EXEC_RESULT { get; set; }

        /// <summary>
        /// 执行备注
        /// </summary>
        public string EXEC_REMARK { get; set; }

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
