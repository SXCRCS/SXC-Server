using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class T_SYS_LOG : IEntity
    {
        /// <summary>
        /// 自增主键
        /// </summary>
        [Identifier(true)]
        public int LOG_ID { get; set; }

        /// <summary>
        /// 时间
        /// </summary>
        public DateTime LOG_TIME { get; set; }

        /// <summary>
        /// 消息
        /// </summary>
        public string LOG_MSG { get; set; }

        /// <summary>
        /// 用户
        /// </summary>
        public int? LOG_USER { get; set; }

        /// <summary>
        /// 地址
        /// </summary>
        public string LOG_IP { get; set; }

        /// <summary>
        /// 请求
        /// </summary>
        public string LOG_REQ { get; set; }

        /// <summary>
        /// 数据
        /// </summary>
        public string LOG_DATA { get; set; }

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
