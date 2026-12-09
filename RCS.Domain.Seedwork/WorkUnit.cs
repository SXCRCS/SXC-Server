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
}
