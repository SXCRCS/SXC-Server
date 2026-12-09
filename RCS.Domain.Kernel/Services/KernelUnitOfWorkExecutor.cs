using Microsoft.Extensions.DependencyInjection;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 单例内核领域服务与 Scoped 仓储之间的统一工作单元执行器：
/// 每次操作创建独立 DI Scope，通过 Seedwork.IUnitOfWork + INotification 管理事务提交、回滚与死锁重试，
/// 使 Domain.Kernel 无需直接引用 Infrastructure.Database。
/// </summary>
public sealed class KernelUnitOfWorkExecutor(IServiceScopeFactory scopes)
{
    public async Task<T> ExecuteAsync<T>(Func<IServiceProvider, Task<T>> work, bool checkNotification = false, bool retryOnDeadlock = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var uow = sp.GetRequiredService<IUnitOfWork>();
            var notification = checkNotification ? sp.GetService<INotification>() : null;
            using (uow.Enter())
            {
                try
                {
                    var result = await work(sp).ConfigureAwait(false);
                    if (notification is { Count: > 0 })
                    {
                        throw new InvalidOperationException("业务回写失败（已回滚）：" + string.Join("；", notification.Select(n => $"{n.ErrorCode} {n.ErrorMessage}")));
                    }
                    uow.Exit();
                    return result;
                }
                catch (Exception ex)
                {
                    uow.Catch(ex);
                    if (retryOnDeadlock && attempt == 0 && uow.IsDeadlock)
                    {
                        continue;
                    }
                    throw;
                }
            }
        }
    }

    public Task ExecuteAsync(Func<IServiceProvider, Task> work, bool checkNotification = false, bool retryOnDeadlock = false) =>
        ExecuteAsync<bool>(async sp =>
        {
            await work(sp).ConfigureAwait(false);
            return true;
        }, checkNotification, retryOnDeadlock);

    public T ExecuteSync<T>(Func<IServiceProvider, Task<T>> work, bool checkNotification = false, bool retryOnDeadlock = false) =>
        Task.Run(() => ExecuteAsync(work, checkNotification, retryOnDeadlock)).GetAwaiter().GetResult();

    public void ExecuteSync(Func<IServiceProvider, Task> work, bool checkNotification = false, bool retryOnDeadlock = false) =>
        Task.Run(() => ExecuteAsync(work, checkNotification, retryOnDeadlock)).GetAwaiter().GetResult();
}
