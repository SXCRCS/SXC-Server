using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class T_DEVICE_MAIN : IEntity
    {
        /// <summary>
        /// 主键
        /// </summary>
        [Identifier]
        public string DEVICE_ID { get; set; }

        /// <summary>
        /// 设备类型
        /// </summary>
        public string DEVICE_TYPE { get; set; }

        /// <summary>
        /// 设备驱动
        /// </summary>
        public string DEVICE_DRIVER { get; set; }

        /// <summary>
        /// 设备参数
        /// </summary>
        public string DEVICE_PARAMS { get; set; }

        /// <summary>
        /// 影响路径
        /// </summary>
        public string DEVICE_ROUTES { get; set; }

        /// <summary>
        /// 容量
        /// </summary>
        public int DEVICE_CAPACITY { get; set; }

        /// <summary>
        /// 负载
        /// </summary>
        public int DEVICE_LOADED { get; set; }

        /// <summary>
        /// 状态
        /// </summary>
        public string DEVICE_STATUS { get; set; }

        /// <summary>
        /// 状态时间
        /// </summary>
        public DateTime DEVICE_STATUS_TIME { get; set; }

        /// <summary>
        /// 错误码
        /// </summary>
        public long DEVICE_ERROR { get; set; }

        /// <summary>
        /// 指令
        /// </summary>
        public int DEVICE_TASK { get; set; }

        /// <summary>
        /// 预约锁
        /// </summary>
        public string DEVICE_LOCK { get; set; }

        /// <summary>
        /// 实时数据
        /// </summary>
        public string DEVICE_DATA { get; set; }

        /// <summary>
        /// 标识
        /// </summary>
        public bool DEVICE_FLAG { get; set; }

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
