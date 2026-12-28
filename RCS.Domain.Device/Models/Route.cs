using System.Collections.Generic;
using System.Linq;

namespace Kean.Domain.Device.Models
{
    /// <summary>
    /// 路径
    /// </summary>
    public class Route
    {
        /// <summary>
        /// 起终点相同的几条里用哪条：启用的、权重小的、编号小的先用。算路和对向检查用同一条
        /// </summary>
        public static Route Pick(IEnumerable<Route> same) => same.OrderByDescending(r => r.Enabled).ThenBy(r => r.Weight).ThenBy(r => r.Id).First();

        /// <summary>
        /// 标识
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// 起点
        /// </summary>
        public string Start { get; set; }

        /// <summary>
        /// 终点
        /// </summary>
        public string End { get; set; }

        /// <summary>
        /// 权重
        /// </summary>
        public int Weight { get; set; }

        /// <summary>
        /// 负载
        /// </summary>
        public int Load { get; set; }

        /// <summary>
        /// 健康状态
        /// </summary>
        public bool Healthy { get; set; }

        /// <summary>
        /// 是否可用
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// shk：发送检测表达式（ROUTE_CHECK），写法见 Checks/SendCheck
        /// D12001.字节.开关位 = 1 → 有货；= 0 → 没货      I12001 	空闲（完成不算设备空闲） L12001 逻辑有货 L-12001 逻辑没货 
        /// J12001 空闲并且没货，并且没有到当前的任务存在
        /// </summary>
        public string Check { get; set; }

        /// <summary>
        /// shk：动作配方（ROUTE_ACTION），写法见 Checks/RouteAction；为空按驱动默认拆分
        /// 输送机 1 正转（自己到自己）、2 反转、6 送出  穿梭车 2 取货、3 送货、7 运动  提升机 不配（换层走内核提升机端口，运货 PLC 自控） 0 这条边不生成指令
        /// 提升机不用配置，换层归于内核资源
        /// 起点执行   关键移动设备执行   S = 起点设备，E = 终点设备
        /// </summary>
        public string Action { get; set; }
    }
}
