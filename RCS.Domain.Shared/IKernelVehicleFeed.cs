namespace Kean.Domain.Shared
{
    /// <summary>
    /// 车辆实时上行反馈入口（跨领域进程级单例契约，由调度内核领域实现）：
    /// 连接层收帧 / 断线后直接内存投递，内部按 rmsId 路由至该车无锁邮箱，无需每帧建 DI Scope 或走 CommandBus。
    /// </summary>
    public interface IKernelVehicleFeed
    {
        /// <summary>投递一帧原始 TCP 状态报文（只入队，不阻塞连接消费线程）</summary>
        void PostRawFrame(int rmsId, byte[] frame);

        /// <summary>投递车辆断线通知（与状态帧保持同车顺序）</summary>
        void PostOffline(int rmsId);
    }
}
