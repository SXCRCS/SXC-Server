using Kean.Domain.Device.Protocols;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Lifts
{
    /// <summary>
    /// shk：提升机换层的无状态单步操作（实现：RCS.Infrastructure.Connection 的 LiftService，唯一写提升机 DB1 的地方）。
    /// shk：lift = 提升机设备号（T_DEVICE_MAIN.DEVICE_ID，如 "15001"）；layer = 内核地图层号，目标设备取设备参数 conveyor{layer}。
    /// shk：服务不记住换层走到哪一步，调哪一步做哪一步；同一台提升机的写入串行。等待类单步没有超时，只随 ct 取消结束；
    /// shk：提升机报故障时等待类单步立即返回故障原因（调用方标故障、报警，稍后再等，人工复位 / 重发后可继续）。设计见 docs/提升机换层重构设计.md 第五节。
    /// </summary>
    public interface ILiftOperator
    {
        /// <summary>
        /// shk：取车：写字节 1~7（取车 2、任务号、conveyor{layer}），再头写 1。上一单被取消、提升机还没做完的先等它做完并应答；
        /// 上一次的 6 提升机还没收走也先等。提升机在故障、手动时不下发
        /// </summary>
        Task<LiftResult> SendPickupAsync(string lift, int layer, int taskNo, CancellationToken ct = default);

        /// <summary>shk：等进车：取车完成（状态 2 且任务号一致）则头写 2 应答；再等进车门控（空闲 + 停在起始层 + .0 无物 + .1 到位 + .2 允许进车）。没见到这次取车完成，门控满足也不算</summary>
        Task<LiftResult> WaitEntryReadyAsync(string lift, int layer, int taskNo, CancellationToken ct = default);

        /// <summary>shk：进车完成并送车：等 .0 有物，写字节 8 = 5，再写送车命令（3、任务号、conveyor{toLayer}）、头写 1</summary>
        Task<LiftResult> EntryDoneAndSendAsync(string lift, int toLayer, int taskNo, CancellationToken ct = default);

        /// <summary>shk：等出车：送车完成则头写 2 应答；再等出车门控（停在目标层 + .1 到位 + .3 允许出车）</summary>
        Task<LiftResult> WaitExitReadyAsync(string lift, int toLayer, int taskNo, CancellationToken ct = default);

        /// <summary>shk：出车完成：只写字节 9 = 6（提升机解锁；也用于取消 / 结束换层）</summary>
        Task<LiftResult> ExitDoneAsync(string lift, CancellationToken ct = default);

        /// <summary>shk：只读一次 DB2 状态（重启后判断旧命令 PLC 收到没有）；读不到时 Result 失败、Status 为 null</summary>
        Task<(LiftResult Result, ElevatorStatus Status)> ReadStatusAsync(string lift, CancellationToken ct = default);

        /// <summary>shk：复位：只写头字节，先 0 后 4；不动 5、6</summary>
        Task<LiftResult> ResetAsync(string lift, CancellationToken ct = default);

        /// <summary>shk：人工重发：用同一命令、同一任务号、同一目标设备重写字节 1~7、头写 1</summary>
        Task<LiftResult> ResendAsync(string lift, ElevatorCommand command, int taskNo, uint target, CancellationToken ct = default);

        /// <summary>shk：该提升机第 layer 层的层间线设备号（设备参数 conveyor{layer}）；没配返回 false</summary>
        Task<(bool Found, uint Target)> GetTargetAsync(string lift, int layer, CancellationToken ct = default);
    }

    /// <summary>
    /// shk：单步结果。Ok = 成功 / 条件满足；否则 Reason 说明，Fault = 提升机故障码（状态 &gt; 2），0 = 不是提升机故障（没配置、写失败、被取消等）。
    /// MaybeSent = 命令写到最后一步才出错，提升机收到没有说不清，不能自动再写；失败而它为 false，就是肯定没下发
    /// </summary>
    public sealed record LiftResult(bool Ok, string Reason = null, int Fault = 0, bool MaybeSent = false)
    {
        public static readonly LiftResult Success = new(true);
        public static LiftResult Fail(string reason, int fault = 0) => new(false, reason, fault);
    }
}
