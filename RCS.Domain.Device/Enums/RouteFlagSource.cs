namespace Kean.Domain.Device.Enums
{
    /// <summary>
    /// 路径启停变化的来源（写入 T_DEVICE_ROUTE.FLAG_CHANGE_SOURCE）
    /// </summary>
    public static class RouteFlagSource
    {
        /// <summary>
        /// 人工单独启停一段路径
        /// </summary>
        public const string Route = "route";

        /// <summary>
        /// 设备启停连带
        /// </summary>
        public const string Device = "device";
    }
}
