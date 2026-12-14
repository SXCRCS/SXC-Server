using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>人工原地取 / 放货的载货判据：动作前能不能做、动作后该格有没有货</summary>
    public static class ManualCargo
    {
        /// <summary>车上是否带货：有空闲证据时按顶升位置 + 载货判（空车停在货下方不算带货），否则按载货遥测</summary>
        public static bool IsCarrying(VehicleView v) => (v.IdleConfirmed ? v.Carrying : null) ?? v.Load == LoadState.Loaded;

        /// <summary>不能执行的原因；null = 可以执行</summary>
        public static string? RejectReason(bool pickUp, bool carrying) => pickUp && carrying ? "车上已经有货" : null;

        /// <summary>动作完成后该格是否有货；null = 没有发生货物交接，不改货位状态（空顶、空放）</summary>
        public static bool? CellLoadedAfter(bool pickUp, bool wasCarrying, LoadState? loadAfter) =>
            pickUp ? loadAfter == LoadState.Loaded ? false : null
            : wasCarrying ? true : null;
    }
}
