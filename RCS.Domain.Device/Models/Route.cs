namespace Kean.Domain.Device.Models
{
    /// <summary>
    /// 路径
    /// </summary>
    public class Route
    {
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
    }
}
