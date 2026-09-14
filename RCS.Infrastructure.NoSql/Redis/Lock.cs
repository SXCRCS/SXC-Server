using System;

namespace Kean.Infrastructure.NoSql.Redis
{
    /// <summary>
    /// 分布式锁
    /// </summary>
    public class Lock : IDisposable
    {
        private readonly object _key;
        private readonly object _value;

        /// <summary>
        /// 初始化 Kean.Infrastructure.NoSql.Redis.Lock 类的新实例
        /// </summary>
        /// <param name="key">键</param>
        /// <param name="value">值</param>
        internal Lock(object key, object value)
        {
            _key = key;
            _value = value;
        }

        /// <summary>
        /// 释放锁
        /// </summary>
        internal event Action<object, object> OnRelease;

        /*
         * 实现 System.IDisposable.Dispose() 方法
         */
        public void Dispose()
        {
            OnRelease(_key, _value);
            foreach (var item in OnRelease.GetInvocationList())
            {
                OnRelease -= (Action<object, object>)item;
            }
        }
    }
}
