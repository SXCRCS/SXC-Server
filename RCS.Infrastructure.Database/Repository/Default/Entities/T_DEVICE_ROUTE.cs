using System;

namespace Kean.Infrastructure.Database.Repository.Default.Entities
{
    public class T_DEVICE_ROUTE : IEntity
    {
        /// <summary>
        /// 主键
        /// </summary>
        [Identifier]
        public int ROUTE_ID { get; set; }

        /// <summary>
        /// 起点
        /// </summary>
        public string ROUTE_START { get; set; }

        /// <summary>
        /// 终点
        /// </summary>
        public string ROUTE_END { get; set; }

        /// <summary>
        /// 权重
        /// </summary>
        public int ROUTE_WEIGHT { get; set; }

        /// <summary>
        /// 负载
        /// </summary>
        public int ROUTE_LOAD { get; set; }

        /// <summary>
        /// 状态
        /// </summary>
        public bool ROUTE_STATUS { get; set; }

        /// <summary>
        /// 标识
        /// </summary>
        public bool ROUTE_FLAG { get; set; }

        /// <summary>
        /// shk：发送检测表达式（Version_008 加的列）
        /// </summary>
        public string ROUTE_CHECK { get; set; }

        /// <summary>
        /// shk：动作配方（Version_009 加的列）
        /// </summary>
        public string ROUTE_ACTION { get; set; }

        /// <summary>
        /// 创建时间
        /// </summary>
        public DateTime CREATE_TIME { get; set; }

        /// <summary>
        /// 更新时间
        /// </summary>
        public DateTime UPDATE_TIME { get; set; }

        /// <summary>最近一次启停变化时间</summary>
        public DateTime? FLAG_CHANGED_AT { get; set; }

        /// <summary>最近一次启停变化来源：route 单段操作 / device 设备启停连带</summary>
        public string FLAG_CHANGE_SOURCE { get; set; }

        /// <summary>最近一次启停变化操作人</summary>
        public string FLAG_CHANGED_BY { get; set; }

        /// <summary>最近一次启停连带触发设备号</summary>
        public string FLAG_CHANGE_DEVICE { get; set; }

        /// <summary>最近一次健康变化时间</summary>
        public DateTime? HEALTH_CHANGED_AT { get; set; }

        /// <summary>最近一次健康变化触发设备号</summary>
        public string HEALTH_CHANGE_DEVICE { get; set; }

        /// <summary>最近一次健康变化状态：fault / offline / recovered</summary>
        public string HEALTH_CHANGE_STATE { get; set; }

        /// <summary>最近一次健康变化故障码</summary>
        public int? HEALTH_CHANGE_ERROR { get; set; }
    }
}
