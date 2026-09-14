using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class T_DEVICE_ERROR : IEntity
    {
        /// <summary>
        /// 主键
        /// </summary>
        [Identifier(true)]
        public int ERROR_ID { get; set; }

        /// <summary>
        /// 设备
        /// </summary>
        public string ERROR_DEVICE { get; set; }

        /// <summary>
        /// 故障码
        /// </summary>
        public int ERROR_CODE { get; set; }

        /// <summary>
        /// 发生时间
        /// </summary>
        public DateTime ERROR_START { get; set; }

        /// <summary>
        /// 消除时间
        /// </summary>
        public DateTime ERROR_END { get; set; }

        /// <summary>
        /// 持续时长
        /// </summary>
        [Computed]
        public int ERROR_DURATION { get; set; }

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
