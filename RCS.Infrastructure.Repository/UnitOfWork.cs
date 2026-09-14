using Kean.Domain;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository;
using System;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 工作单元
    /// </summary>
    public sealed class UnitOfWork(
        IDatabaseCollection databaseCollection  // 数据库连接集合
    ) : IUnitOfWork
    {
        /*
         * 实现接口 Kean.Domain.IUnitOfWork.Number ，表示单元号
         */
        public int Number { get; private set; }

        /*
         * 实现接口 Kean.Domain.IUnitOfWork.IsEntered ，表示是否已打开仓库
         */
        public bool IsEntered { get; private set; }

        /*
         * 实现接口 Kean.Domain.IUnitOfWork.IsDeadlock ，表示是否是否死锁
         */
        public bool IsDeadlock { get; private set; }

        /*
         * 实现接口 Kean.Domain.IUnitOfWork.Enter ，表示工作单元打开仓库连接
         */
        public IUnitOfWork Enter()
        {
            Number = Math.Abs(new object().GetHashCode());
            IsEntered = true;
            IsDeadlock = false;
            return this;
        }

        /*
         * 实现接口 Kean.Domain.IUnitOfWork.Exit ，表示工作单元提交更改并退出
         * 一般应该表示工作单元的结束
         */
        public IUnitOfWork Exit()
        {
            foreach (var item in databaseCollection)
            {
                item.Save();
            }
            Number = 0;
            IsEntered = false;
            return this;
        }

        /*
         * 实现接口 Kean.Domain.IUnitOfWork.Catch ，表示捕获异常
         */
        public IUnitOfWork Catch(Exception exception)
        {
            IsDeadlock = Deadlock.Assert(exception);
            return this;
        }

        /*
         * 实现 System.IDisposable.Dispose
         * 释放事务，关闭连接
         */
        public void Dispose()
        {
            foreach (var item in databaseCollection)
            {
                item.Flush();
            }
            IsEntered = false;
        }
    }
}

