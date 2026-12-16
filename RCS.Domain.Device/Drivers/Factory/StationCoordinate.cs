namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// shk：站台（四向车接驳口）的格位。
    /// 一条输送线在地图上占两个格时，四向车取货和放货可能在不同格：
    ///   "pickCoordinate"：四向车在这里**取货**（入库：接驳口 → 巷道，作为四向车指令的起点格）
    ///   "dropCoordinate"：四向车在这里**放货**（出库：巷道 → 接驳口，作为四向车指令的终点格）
    /// 没配的话都退回原来的 "coordinate"（单格站台照旧只配 coordinate）。
    /// 路线方向决定用哪个：边是"接驳口 → 巷道"就用取货格，"巷道 → 接驳口"就用放货格。
    /// </summary>
    public static class StationCoordinate
    {
        /// <summary>
        /// 四向车取货格
        /// </summary>
        public static string Pick(Models.Device device) =>
            device?.Parameter?.Value<string>("pickCoordinate") ?? device?.Parameter?.Value<string>("coordinate");

        /// <summary>
        /// 四向车放货格
        /// </summary>
        public static string Drop(Models.Device device) =>
            device?.Parameter?.Value<string>("dropCoordinate") ?? device?.Parameter?.Value<string>("coordinate");
    }
}
