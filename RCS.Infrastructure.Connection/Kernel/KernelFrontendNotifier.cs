using Kean.Domain.Device.Connections;
using Kean.Domain.Kernel.Connections;
using Newtonsoft.Json.Linq;
using System;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection.Kernel
{
    /// <summary>
    /// 前端监控推送适配器（实现 Kernel.Connections.IKernelFrontendNotifier）：
    /// 隔离 Domain.Device 的 ISocketConnection，避免 Domain.Kernel 反向依赖 Domain.Device。
    /// </summary>
    public sealed class KernelFrontendNotifier(ISocketConnection socket) : IKernelFrontendNotifier
    {
        public async Task BroadcastCellLoadedAsync(string cellCode, int loaded)
        {
            if (string.IsNullOrEmpty(cellCode)) return;
            await socket.Broadcast(cellCode, new JObject
            {
                ["loaded"] = loaded,
                ["state"] = "offline",
            }).ConfigureAwait(false);
        }

        public async Task BroadcastVehicleStateAsync(int rmsId, int loaded, string state, int error, int instruction)
        {
            await socket.Broadcast(rmsId.ToString(), new JObject
            {
                ["loaded"] = loaded,
                ["state"] = state,
                ["error"] = error,
                ["instruction"] = instruction,
            }).ConfigureAwait(false);
        }
    }
}
