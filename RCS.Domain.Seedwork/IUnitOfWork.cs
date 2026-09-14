using System;

namespace Kean.Domain
{
    /// <summary>
    /// 表示工作单元
    /// </summary>
    public interface IUnitOfWork : IDisposable
    {
        /// <summary>
        /// 单元号
        /// </summary>
        int Number { get; }

        /// <summary>
        /// 获取是否进入工作单元
        /// </summary>
        bool IsEntered { get; }

        /// <summary>
        /// 获取工作单元是否死锁
        /// </summary>
        bool IsDeadlock { get; }

        /// <summary>
        /// 进入工作单元
        /// </summary>
        IUnitOfWork Enter();

        /// <summary>
        /// 退出工作单元。如果开启了仓库事务，则提交
        /// </summary>
        IUnitOfWork Exit();

        /// <summary>
        /// 捕获异常
        /// </summary>
        /// <param name="exception">异常</param>
        IUnitOfWork Catch(Exception exception);
    }
}
