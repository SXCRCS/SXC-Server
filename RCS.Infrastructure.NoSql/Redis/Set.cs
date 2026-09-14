using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Infrastructure.NoSql.Redis
{
    /// <summary>
    /// 集合类型
    /// </summary>
    public sealed class Set : IValue<Set.Value>, IDisposable
    {
        private readonly ConcurrentDictionary<string, Value> _values;

        /// <summary>
        /// 初始化 Kean.Infrastructure.NoSql.Redis.Set 类的新实例
        /// </summary>
        internal Set()
        {
            _values = new();
        }

        /// <summary>
        /// 遍历处理
        /// </summary>
        internal event Func<string, Task<IEnumerable<string>>> OnRange;

        /// <summary>
        /// 添加处理
        /// </summary>
        internal event Func<string, string, Task> OnAdd;

        /// <summary>
        /// 移除处理
        /// </summary>
        internal event Func<string, string, Task> OnRemove;

        /// <summary>
        /// 获取集合
        /// </summary>
        /// <param name="key">键</param>
        /// <returns>集合</returns>
        public Value this[string key]
        {
            get
            {
                if (!_values.ContainsKey(key))
                {
                    var value = new Value(key);
                    value.OnRange += OnRange;
                    value.OnAdd += OnAdd;
                    value.OnRemove += OnRemove;
                    _values.TryAdd(key, value);
                }
                return _values[key];
            }
        }

        /// <summary>
        /// 集合值
        /// </summary>
        public sealed class Value
        {
            private readonly string _key;

            /// <summary>
            /// 初始化 Kean.Infrastructure.NoSql.Redis.Set.Value 类的新实例
            /// </summary>
            /// <param name="key"></param>
            internal Value(string key) => _key = key;

            /// <summary>
            /// 遍历处理
            /// </summary>
            internal event Func<string, Task<IEnumerable<string>>> OnRange;

            /// <summary>
            /// 添加处理
            /// </summary>
            internal event Func<string, string, Task> OnAdd;

            /// <summary>
            /// 移除处理
            /// </summary>
            internal event Func<string, string, Task> OnRemove;

            /// <summary>
            /// 遍历
            /// </summary>
            /// <returns>值</returns>
            public Task<IEnumerable<string>> Range() => OnRange(_key);

            /// <summary>
            /// 添加项
            /// </summary>
            /// <param name="value">值</param>
            public Task Add(string value) => OnAdd(_key, value);

            /// <summary>
            /// 移除项
            /// </summary>
            /// <param name="value">值</param>
            public Task Remove(string value) => OnRemove(_key, value);
        }

        /*
         * 实现 System.IDisposable.Dispose() 方法
         */
        public void Dispose()
        {
            foreach (var item in _values)
            {
                item.Value.OnRange -= OnRange;
                item.Value.OnAdd -= OnAdd;
                item.Value.OnRemove -= OnRemove;
            }
        }
    }
}
