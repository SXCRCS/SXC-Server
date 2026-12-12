using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Shared;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Command.Implements;

public sealed record SimulationResetResult(bool Committed, bool Started, string Backup, string Message);

public sealed class SimulationResetService(KernelHost host, KernelOptions options,
    IKernelSessionFactory factory, ISimulationResetStore store, ILogger<SimulationResetService> log)
{
    public async Task<SimulationResetResult> RunAsync(int userId, bool full, CancellationToken ct)
    {
        if (!await store.IsAdminAsync(userId, ct)) throw new UnauthorizedAccessException();
        if (options.Mode != KernelMode.Active || !options.AutoRegisterVehicles)
            throw new ResetRejectedException("重置需要 Active 模式和车辆自动登记。");
        if (!await host.LifecycleGate.WaitAsync(0, ct))
            throw new ResetRejectedException("内核正在启停或重置，请稍后再试。");
        try
        {
            await SimulationIntake.Gate.WaitAsync(ct);
            try
            {
                var site = options.SiteId;
                await store.ValidateAsync(site, full, ct);
                // 越过停机点后，浏览器关闭也必须完成事务和重启。
                var previous = host.Detach();
                if (previous != null)
                {
                    await previous.DisposeAsync();
                    if (!previous.ShutdownSucceeded)
                        throw new ResetRejectedException("旧会话未完全停止，未清理数据库。请重启服务后再试。");
                }
                string backup;
                try
                {
                    backup = await store.ResetAsync(site, full, userId, CancellationToken.None);
                    log.LogWarning("模拟重置已提交，场地 {Site}，用户 {UserId}，完整重置 {Full}，备份 {Backup}", site, userId, full, backup);
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "模拟重置事务失败，场地 {Site}", site);
                    if (previous != null) await RestartAsync(false);
                    throw;
                }
                var started = await RestartAsync(true);
                return new(true, started, backup, started
                    ? "重置已提交，内核已启动。车辆全部重新登记后恢复派车。"
                    : "重置已提交，但内核启动失败。请查看服务日志，勿重复重置。");

                async Task<bool> RestartAsync(bool waitForVehicles)
                {
                    try
                    {
                        var session = await factory.BuildAsync(options.Mode, $"simulation-reset/{userId}", CancellationToken.None);
                        if (waitForVehicles) session.WaitForRegistration();
                        if (host.Attach(session)) return true;
                        await session.DisposeAsync();
                    }
                    catch (Exception ex) { log.LogError(ex, "重置后启动内核失败，场地 {Site}", site); }
                    return false;
                }
            }
            finally { SimulationIntake.Gate.Release(); }
        }
        finally { host.LifecycleGate.Release(); }
    }
}
