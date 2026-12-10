using Microsoft.Extensions.DependencyInjection;
using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 工作单元执行入口（Scoped）
    /// </summary>
    public sealed class WorkUnit(
        ICommandBus commandBus,         // 命令总线
        INotification notification      // 总线通知
    ) : IWorkUnit
    {
        /*
         * 实现接口 Kean.Domain.IWorkUnit.Execute
         * shk：结果经闭包带回（死锁重放时以最后一次为准）；作用逻辑：CommandBus 把异常包了一层 Exception(hash)，这里还原成原异常，调用方可按原类型处理；
         * shk：通知阻止了提交但 CommandBus 不抛，这里补抛，避免调用方误以为已落库【内核集成开发规格§3】
         */
        public async Task<T> Execute<T>(Func<IServiceProvider, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            var result = default(T);
            var before = notification.Count;
            try
            {
                await commandBus.Execute(new WorkUnitCommand
                {
                    Work = async (sp, _) => result = await work(sp).ConfigureAwait(false),
                    Replayable = replayable
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex.GetType() == typeof(Exception) && ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            }
            if (notification.Count > before)
            {
                throw new InvalidOperationException("业务回写失败（已回滚）：" + string.Join("；", notification.Skip(before).Select(n => $"{n.ErrorCode} {n.ErrorMessage}")));
            }
            return result;
        }

        /*
         * 实现接口 Kean.Domain.IWorkUnit.Execute
         */
        public Task Execute(Func<IServiceProvider, Task> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            return Execute<bool>(async sp =>
            {
                await work(sp).ConfigureAwait(false);
                return true;
            }, replayable, cancellationToken);
        }
    }

    /// <summary>
    /// 后台工作单元入口（Singleton）
    /// </summary>
    public sealed class BackgroundWorkUnit(
        IServiceScopeFactory scopeFactory   // 作用域工厂
    ) : IBackgroundWorkUnit
    {
        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit.Execute
         * shk：每次新建作用域，结束即释放（连接、事务随 IUnitOfWork.Dispose 回收）【内核集成开发规格§3】
         */
        public async Task<T> Execute<T>(Func<IServiceProvider, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            using var scope = scopeFactory.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IWorkUnit>().Execute(work, replayable, cancellationToken).ConfigureAwait(false);
        }

        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit.Execute
         */
        public async Task Execute(Func<IServiceProvider, Task> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            using var scope = scopeFactory.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IWorkUnit>().Execute(work, replayable, cancellationToken).ConfigureAwait(false);
        }

        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit.ExecuteSync
         * shk：放到线程池跑再同步等，避免在有同步上下文的调用方上死锁
         */
        public T ExecuteSync<T>(Func<IServiceProvider, Task<T>> work, bool replayable = false) =>
            Task.Run(() => Execute(work, replayable)).GetAwaiter().GetResult();

        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit.ExecuteSync
         */
        public void ExecuteSync(Func<IServiceProvider, Task> work, bool replayable = false) =>
            Task.Run(() => Execute(work, replayable)).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 带仓储的工作单元（Scoped）
    /// </summary>
    public sealed class WorkUnit<TRepository>(
        IWorkUnit workUnit,         // 工作单元（事务）
        TRepository repository      // 仓储（与事务同一作用域）
    ) : IWorkUnit<TRepository>
    {
        /*
         * 实现接口 Kean.Domain.IWorkUnit<TRepository>.Execute
         */
        public Task<T> Execute<T>(Func<TRepository, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            return workUnit.Execute(_ => work(repository), replayable, cancellationToken);
        }
    }

    /// <summary>
    /// 带两个仓储的工作单元（Scoped）
    /// </summary>
    public sealed class WorkUnit<TFirst, TSecond>(
        IWorkUnit workUnit,         // 工作单元（事务）
        TFirst first,               // 仓储一
        TSecond second              // 仓储二
    ) : IWorkUnit<TFirst, TSecond>
    {
        /*
         * 实现接口 Kean.Domain.IWorkUnit<TFirst, TSecond>.Execute
         */
        public Task<T> Execute<T>(Func<TFirst, TSecond, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            return workUnit.Execute(_ => work(first, second), replayable, cancellationToken);
        }
    }

    /// <summary>
    /// 带仓储的后台工作单元（Singleton）
    /// </summary>
    public sealed class BackgroundWorkUnit<TRepository>(
        IScopeFactory<IWorkUnit<TRepository>> scopes    // 每次调用新建一个作用域
    ) : IBackgroundWorkUnit<TRepository>
    {
        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit<TRepository>.Execute
         */
        public async Task<T> Execute<T>(Func<TRepository, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            using var scoped = scopes.Create();
            return await scoped.Service.Execute(work, replayable, cancellationToken).ConfigureAwait(false);
        }

        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit<TRepository>.Execute
         */
        public Task Execute(Func<TRepository, Task> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            return Execute<bool>(async repository =>
            {
                await work(repository).ConfigureAwait(false);
                return true;
            }, replayable, cancellationToken);
        }

        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit<TRepository>.ExecuteSync
         * 放到线程池跑再同步等，避免在有同步上下文的调用方上死锁
         */
        public T ExecuteSync<T>(Func<TRepository, Task<T>> work, bool replayable = false) =>
            Task.Run(() => Execute(work, replayable)).GetAwaiter().GetResult();

        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit<TRepository>.ExecuteSync
         */
        public void ExecuteSync(Func<TRepository, Task> work, bool replayable = false) =>
            Task.Run(() => Execute(work, replayable)).GetAwaiter().GetResult();
    }

    /// <summary>
    /// 带两个仓储的后台工作单元（Singleton）
    /// </summary>
    public sealed class BackgroundWorkUnit<TFirst, TSecond>(
        IScopeFactory<IWorkUnit<TFirst, TSecond>> scopes    // 每次调用新建一个作用域
    ) : IBackgroundWorkUnit<TFirst, TSecond>
    {
        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit<TFirst, TSecond>.Execute
         */
        public async Task<T> Execute<T>(Func<TFirst, TSecond, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            using var scoped = scopes.Create();
            return await scoped.Service.Execute(work, replayable, cancellationToken).ConfigureAwait(false);
        }

        /*
         * 实现接口 Kean.Domain.IBackgroundWorkUnit<TFirst, TSecond>.Execute
         */
        public Task Execute(Func<TFirst, TSecond, Task> work, bool replayable = false, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(work);
            return Execute<bool>(async (first, second) =>
            {
                await work(first, second).ConfigureAwait(false);
                return true;
            }, replayable, cancellationToken);
        }
    }

    /// <summary>
    /// 作用域工厂（Singleton）：整个框架里只有这里（与 EventBus 一样属于基础设施）从容器取服务
    /// </summary>
    public sealed class ScopeFactory<TService>(
        IServiceScopeFactory scopeFactory   // 作用域工厂
    ) : IScopeFactory<TService>
    {
        /*
         * 实现接口 Kean.Domain.IScopeFactory<TService>.Create
         */
        public IScoped<TService> Create()
        {
            var scope = scopeFactory.CreateScope();
            try
            {
                return new Scoped(scope, scope.ServiceProvider.GetRequiredService<TService>());
            }
            catch
            {
                scope.Dispose();
                throw;
            }
        }

        private sealed class Scoped(IServiceScope scope, TService service) : IScoped<TService>
        {
            public TService Service => service;

            public void Dispose() => scope.Dispose();
        }
    }
}
