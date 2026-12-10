using System;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain
{
    /// <summary>
    /// 工作单元执行入口（Scoped）
    /// shk：在当前作用域经 CommandBus 执行一段仓储读写；作用逻辑：外层已有命令（工作单元已进入）时并入外层、由外层提交，否则本次即一个短事务【内核集成开发规格§3】
    /// </summary>
    public interface IWorkUnit
    {
        /// <summary>
        /// 执行并返回结果。异常、通知、提交失败都抛给调用方；返回即表示已真正提交（并入外层时由外层提交）
        /// </summary>
        /// <param name="work">工作内容</param>
        /// <param name="replayable">是否允许死锁重试（整体重放）</param>
        /// <param name="cancellationToken">取消标记</param>
        Task<T> Execute<T>(Func<IServiceProvider, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// 执行
        /// </summary>
        Task Execute(Func<IServiceProvider, Task> work, bool replayable = false, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 带仓储的工作单元（Scoped）：仓储经构造函数注入，事务仍是 IWorkUnit → CommandBus 这一套
    /// </summary>
    public interface IWorkUnit<TRepository>
    {
        /// <summary>
        /// 执行并返回结果，语义同 IWorkUnit.Execute
        /// </summary>
        Task<T> Execute<T>(Func<TRepository, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 带两个仓储（同一事务）的工作单元（Scoped）
    /// </summary>
    public interface IWorkUnit<TFirst, TSecond>
    {
        /// <summary>
        /// 执行并返回结果，语义同 IWorkUnit.Execute
        /// </summary>
        Task<T> Execute<T>(Func<TFirst, TSecond, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 带仓储的后台工作单元（Singleton）：供单例在构造函数里声明要用的仓储，每次调用是一个独立作用域和短事务
    /// </summary>
    public interface IBackgroundWorkUnit<TRepository>
    {
        /// <summary>
        /// 新作用域内执行并返回结果
        /// </summary>
        Task<T> Execute<T>(Func<TRepository, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// 新作用域内执行
        /// </summary>
        Task Execute(Func<TRepository, Task> work, bool replayable = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// 同步执行并返回结果（供锁内同步写穿的调用方使用）
        /// </summary>
        T ExecuteSync<T>(Func<TRepository, Task<T>> work, bool replayable = false);

        /// <summary>
        /// 同步执行
        /// </summary>
        void ExecuteSync(Func<TRepository, Task> work, bool replayable = false);
    }

    /// <summary>
    /// 带两个仓储（同一事务）的后台工作单元（Singleton）
    /// </summary>
    public interface IBackgroundWorkUnit<TFirst, TSecond>
    {
        /// <summary>
        /// 新作用域内执行并返回结果
        /// </summary>
        Task<T> Execute<T>(Func<TFirst, TSecond, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// 新作用域内执行
        /// </summary>
        Task Execute(Func<TFirst, TSecond, Task> work, bool replayable = false, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// 作用域工厂（Singleton）：单例 / 长生命周期对象需要 Scoped 服务时，在构造函数里注入本接口，不直接接触容器
    /// </summary>
    public interface IScopeFactory<TService>
    {
        /// <summary>
        /// 新建一个作用域并取出服务；释放返回值即释放作用域
        /// </summary>
        IScoped<TService> Create();
    }

    /// <summary>
    /// 一个作用域内的服务
    /// </summary>
    public interface IScoped<out TService> : IDisposable
    {
        /// <summary>
        /// 服务实例
        /// </summary>
        TService Service { get; }
    }

    /// <summary>
    /// 后台工作单元入口（Singleton）
    /// shk：单例 / 后台服务每次业务新建一个短作用域，在其中经 IWorkUnit 执行；作用逻辑：单例不捕获 Scoped 仓储，每次独立短事务，作用域随调用结束释放【内核集成开发规格§3】
    /// </summary>
    public interface IBackgroundWorkUnit
    {
        /// <summary>
        /// 新作用域内执行并返回结果
        /// </summary>
        Task<T> Execute<T>(Func<IServiceProvider, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// 新作用域内执行
        /// </summary>
        Task Execute(Func<IServiceProvider, Task> work, bool replayable = false, CancellationToken cancellationToken = default);

        /// <summary>
        /// 同步执行并返回结果（供锁内同步写穿的调用方使用）
        /// </summary>
        T ExecuteSync<T>(Func<IServiceProvider, Task<T>> work, bool replayable = false);

        /// <summary>
        /// 同步执行
        /// </summary>
        void ExecuteSync(Func<IServiceProvider, Task> work, bool replayable = false);
    }
}
