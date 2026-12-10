using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 车辆实时上行反馈路由实现（进程级单例）：
    /// 每次读取当前挂载的 KernelSession.Gateway，按 rmsId 路由至该车独立无锁邮箱；
    /// 内核未启动或重启切换会话期间安全跳过，异常按车每 10 秒节流告警、不外抛。
    /// </summary>
    public sealed class KernelVehicleFeed(KernelHost host, ILogger<KernelVehicleFeed> logger) : IKernelVehicleFeed
    {
        private readonly ConcurrentDictionary<int, long> _warnAt = new();

        public void PostRawFrame(int rmsId, byte[] frame)
        {
            if (frame == null || frame.Length == 0) return;
            try
            {
                host.Session?.Gateway.PostRawFrame(rmsId, frame);
            }
            catch (Exception ex)
            {
                WarnThrottled(rmsId, ex);
            }
        }

        public void PostOffline(int rmsId)
        {
            try
            {
                host.Session?.Gateway.PostOffline(rmsId);
            }
            catch (Exception ex)
            {
                WarnThrottled(rmsId, ex);
            }
        }

        private void WarnThrottled(int rmsId, Exception ex)
        {
            long now = Environment.TickCount64;
            if (!_warnAt.TryGetValue(rmsId, out var last) || now - last >= 10000)
            {
                _warnAt[rmsId] = now;
                logger.LogWarning(DomainParameter.LogEventId, ex, "穿梭板【{RmsId}】状态投递调度内核失败（10 秒内同车只记一条）。", rmsId);
            }
        }
    }
}
