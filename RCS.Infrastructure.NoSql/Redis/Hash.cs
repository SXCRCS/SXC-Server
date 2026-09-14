using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Infrastructure.NoSql.Redis
{
    /// <summary>
    /// 哈希类型
    /// </summary>
    public sealed class Hash : IValue<Hash.Value>, IDisposable
    {
        private readonly ConcurrentDictionary<string, Value> _values;

        /// <summary>
        /// 初始化 Kean.Infrastructure.NoSql.Redis.Hash 类的新实例
        /// </summary>
        internal Hash()
        {
            _values = new();
        }

        /// <summary>
        /// 遍历处理
        /// </summary>
        internal event Func<string, Task<IDictionary<string, string>>> OnRange;

        /// <summary>
        /// 读值处理
        /// </summary>
        internal event Func<string, string, Task<string>> OnGet;

        /// <summary>
        /// 写值处理
        /// </summary>
        internal event Func<string, string, string, Task> OnSet;

        /// <summary>
        /// 获取哈希值
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>哈希值</returns>
        public Value this[string key]
        {
            get
            {
                if (!_values.ContainsKey(key))
                {
                    var value = new Value(key);
                    value.OnRange += OnRange;
                    value.OnGet += OnGet;
                    value.OnSet += OnSet;
                    _values.TryAdd(key, value);
                }
                return _values[key];
            }
        }

        /// <summary>
        /// 哈希值
        /// </summary>
        public sealed class Value
        {
            private readonly string _key;

            /// <summary>
            /// 初始化 Kean.Infrastructure.NoSql.Redis.Hash.Value 类的新实例
            /// </summary>
            /// <param name="key"></param>
            internal Value(string key) => _key = key;

            /// <summary>
            /// 遍历处理
            /// </summary>
            internal event Func<string, Task<IDictionary<string, string>>> OnRange;

            /// <summary>
            /// 读值处理
            /// </summary>
            internal event Func<string, string, Task<string>> OnGet;

            /// <summary>
            /// 写值处理
            /// </summary>
            internal event Func<string, string, string, Task> OnSet;

            /// <summary>
            /// 遍历
            /// </summary>
            /// <returns>值</returns>
            public Task<IDictionary<string, string>> Range() => OnRange(_key);

            /// <summary>
            /// 读取字符串
            /// </summary>
            /// <param name="key">键</param>
            /// <returns>值</returns>
            public Task<string> Get(string key) => OnGet(_key, key);

            /// <summary>
            /// 写入字符串
            /// </summary>
            /// <param name="key">键</param>
            /// <param name="value">值</param>
            public Task Set(string key, string value) => OnSet(_key, key, value);
        }

        /*
         * 实现 System.IDisposable.Dispose() 方法
         */
        public void Dispose()
        {
            foreach (var item in _values)
            {
                item.Value.OnRange -= OnRange;
                item.Value.OnGet -= OnGet;
                item.Value.OnSet -= OnSet;
            }
        }
    }
}
