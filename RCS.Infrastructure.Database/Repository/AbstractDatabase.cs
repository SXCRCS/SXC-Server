using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Database.Repository
{
    /// <summary>
    /// 抽象数据库连接
    /// </summary>
    public abstract class AbstractDatabase(IDatabaseCollection databaseCollection, string config) : IDatabase, IDisposable
    {
        protected readonly IDatabaseCollection _databaseCollection = databaseCollection; // 集合
        protected readonly IDriver _driver = Configuration.Configure(config); // 驱动
        protected IDbContext _context; // 连接上下文
        private bool _transaction; // 是否开启事务

        /// <summary>
        /// 获取或设置命令超时（秒）
        /// </summary>
        public int? CommandTimeout
        {
            get => Context.CommandTimeout;
            set => Context.CommandTimeout = value;
        }

        /// <summary>
        /// 获取指定数据库序列的下一个值
        /// </summary>
        public Task<long> NextSequenceAsync(string sequenceName) => Context.NextSequenceAsync(sequenceName);

        /// <summary>
        /// 原子预取一段连续序列号，返回首个值
        /// </summary>
        public Task<long> NextSequenceRangeAsync(string sequenceName, int count) => Context.NextSequenceRangeAsync(sequenceName, count);

        /*
         * 实现 Kean.Infrastructure.Database.Repository.IDatabase.Context
         */
        public IDbContext Context
        {
            get
            {
                if (_context == null || _context.State != ConnectionState.Open)
                {
                    // 事务还没结束连接就断了：前面写的已经撤销，换一条连接接着写会写一条生效一条，整件事要一起失败
                    if (_transaction)
                    {
                        throw new InvalidOperationException("写到一半数据库连接断了，前面写的已经撤销，不能接着写。");
                    }
                    _context?.Dispose();
                    _context = _driver.CreateContext();
                    if (!_databaseCollection.Contains(this))
                    {
                        _databaseCollection.Add(this);
                    }
                }
                if (!_transaction)
                {
                    _context.BeginTransaction();
                    _transaction = true;
                }
                return _context;
            }
        }

        /*
         * 实现 System.IDisposable.Dispose()
         */
        public void Dispose()
        {
            if (_context != null)
            {
                _context.Transaction?.Dispose();
                _context.Dispose();
            }
            if (_databaseCollection.Contains(this))
            {
                _databaseCollection.Remove(this);
            }
        }

        /*
         * 实现 Kean.Infrastructure.Databases.Repository.IDatabase.Save()
         */
        public void Save()
        {
            if (_context != null && _transaction)
            {
                _context.Transaction.Commit();
                _transaction = false;
            }
        }

        /*
         * 实现 Kean.Infrastructure.Databases.Repository.IDatabase.Flush()
         */
        public void Flush()
        {
            if (_transaction)
            {
                // 先清状态：连接好坏都算这一笔结束了，下一笔重新开事务，连接断了的重新开连接
                _transaction = false;
                _context.Transaction.Dispose();
            }
        }

        /*
         * 实现 Kean.Infrastructure.Databases.Repository.IDatabase.From<T>()
         */
        public ISchema<T> From<T>()
             where T : IEntity
            => Context.From<T>();

        /*
         * 实现 Kean.Infrastructure.Databases.Repository.IDatabase.From<T>(string name = null)
         */
        public ISchema<T> From<T>(string name = null)
             where T : IEntity 
            => Context.From<T>(name);

        /*
         * 实现 Kean.Infrastructure.Databases.Repository.IDatabase.From<T1, T2>()
         */
        public ISchema<T1, T2> From<T1, T2>()
             where T1 : IEntity
             where T2 : IEntity 
            => Context.From<T1, T2>();

        /*
         * 实现 Kean.Infrastructure.Databases.Repository.IDatabase.From<T1, T2>(string name1 = null, string name2 = null)
         */
        public ISchema<T1, T2> From<T1, T2>(string name1 = null, string name2 = null)
             where T1 : IEntity
             where T2 : IEntity
            => Context.From<T1, T2>(name1, name2);

        /*
         * 实现 Kean.Infrastructure.Databases.Repository.IDatabase.From<T1, T2, T3>()
         */
        public ISchema<T1, T2, T3> From<T1, T2, T3>()
             where T1 : IEntity
             where T2 : IEntity
             where T3 : IEntity
            => Context.From<T1, T2, T3>();

        /*
         * 实现 Kean.Infrastructure.Databases.Repository.IDatabase.From<T1, T2, T3>(string name1 = null, string name2 = null, string name3 = null)
         */
        public ISchema<T1, T2, T3> From<T1, T2, T3>(string name1 = null, string name2 = null, string name3 = null)
             where T1 : IEntity
             where T2 : IEntity
             where T3 : IEntity
            => Context.From<T1, T2, T3>(name1, name2, name3);
    }
}

