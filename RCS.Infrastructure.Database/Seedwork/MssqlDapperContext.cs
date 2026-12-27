using Dapper;
using Microsoft.Data.SqlClient;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Database
{
    /// <summary>
    /// 基于 Dapper 的 SQL Server 连接上下文
    /// </summary>
    internal sealed class MssqlDapperContext : IDbContext
    {
        private static readonly ConcurrentDictionary<Type, PropertyInfo[]> _metaCache = new();

        private readonly Hashtable _cache = [];
        
        /// <summary>
        /// 构造函数
        /// </summary>
        /// <param name="connectionString">数据库连接字符串</param>
        internal MssqlDapperContext(string connectionString) => Connection = new SqlConnection(connectionString);
        
        public IDbConnection Connection { get; }

        public IDbTransaction Transaction { get; private set; }

        public int? CommandTimeout { get; set; }

        public async Task<long> NextSequenceAsync(string sequenceName)
        {
            if (string.IsNullOrWhiteSpace(sequenceName) || !sequenceName.All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                throw new ArgumentException("Invalid sequence name.", nameof(sequenceName));
            }
            return await ExecuteScalarAsync<long>($"SELECT NEXT VALUE FOR [dbo].[{sequenceName}]", null, Transaction).ConfigureAwait(false);
        }

        public async Task<long> NextSequenceRangeAsync(string sequenceName, int count)
        {
            if (string.IsNullOrWhiteSpace(sequenceName) || !sequenceName.All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                throw new ArgumentException("Invalid sequence name.", nameof(sequenceName));
            }
            if (count <= 1)
            {
                return await NextSequenceAsync(sequenceName).ConfigureAwait(false);
            }
            var sql = $"DECLARE @first sql_variant; EXEC sys.sp_sequence_get_range @sequence_name = N'dbo.{sequenceName}', @range_size = @count, @range_first_value = @first OUTPUT; SELECT CAST(@first AS BIGINT);";
            return await ExecuteScalarAsync<long>(sql, new { count = (long)count }, Transaction).ConfigureAwait(false);
        }

        public Task<int> ExecuteAsync(string sql, object param = null) =>
            ExecuteAsync(sql, param, Transaction);

        public Task<IEnumerable<TRow>> QueryAsync<TRow>(string sql, object param = null) =>
            QueryAsync<TRow>(sql, param, Transaction);

        /// <summary>
        /// 执行用的事务。事务被数据库撤销以后（如被选为死锁牺牲者），接着执行的 SQL 不属于任何事务，会写一条生效一条：
        /// 前面的错误就算被谁接住了，也不许再往下写，整件事一起失败
        /// </summary>
        private IDbTransaction Live(IDbTransaction transaction) => (transaction ?? Transaction) is { Connection: null }
            ? throw new InvalidOperationException("前面的步骤出错，事务已被数据库撤销，不能接着写。")
            : transaction ?? Transaction;

        internal Task<int> ExecuteAsync(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.ExecuteAsync(sql, NormalizeParam(param), Live(transaction), CommandTimeout);

        internal Task<object> ExecuteScalarAsync(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.ExecuteScalarAsync(sql, NormalizeParam(param), Live(transaction), CommandTimeout);

        internal Task<TResult> ExecuteScalarAsync<TResult>(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.ExecuteScalarAsync<TResult>(sql, NormalizeParam(param), Live(transaction), CommandTimeout);

        internal Task<IEnumerable<TRow>> QueryAsync<TRow>(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.QueryAsync<TRow>(sql, NormalizeParam(param), Live(transaction), CommandTimeout);

        internal Task<IEnumerable<dynamic>> QueryAsync(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.QueryAsync<dynamic>(sql, NormalizeParam(param), Live(transaction), CommandTimeout);

        private static object NormalizeParam(object param)
        {
            if (param == null)
            {
                return null;
            }
            if (param is IEnumerable<KeyValuePair<string, object>> kvs)   // 含框架自己的 Parameters
            {
                var dp = new DynamicParameters();
                foreach (var kv in kvs)
                {
                    // 字符串列表（IN）和单个的同一条规则：全是纯英文数字才按 varchar 传，有一个不是就整个按 nvarchar
                    if (kv.Value is IEnumerable<string> texts && texts.All(IsAnsi))
                    {
                        dp.Add(kv.Key, texts.Select(text => new DbString { Value = text, IsAnsi = true }).ToList());
                        continue;
                    }
                    dp.Add(kv.Key, kv.Value, TypeOf(kv.Value));
                }
                return dp;
            }
            if (param is DynamicParameters)
            {
                return param;
            }
            if (param is IEnumerable seq && param is not string && param is not byte[])
            {
                var list = new List<object>();
                foreach (var item in seq)
                {
                    list.Add(NormalizeSingleObject(item));
                }
                return list;
            }
            return NormalizeSingleObject(param);
        }

        // 纯英文数字的按 varchar 传。按 nvarchar 传时，varchar 列（site_id、route_id、job_id……）用不上索引的后几列，
        // 改一行要把整个场地的行都扫一遍、逐行加锁，一台车的行被锁住，别的车都得等；nvarchar 列用 varchar 参数照样走索引
        private static bool IsAnsi(string text) => text != null && text.All(char.IsAscii);

        private static DbType? TypeOf(object value) => value switch
        {
            DateTime => DbType.DateTime2,
            string text when IsAnsi(text) => DbType.AnsiString,
            _ => null
        };

        // 查询、更新、插入的参数类型是同一条规则
        private static object NormalizeSingleObject(object obj)
        {
            if (obj == null || obj is DynamicParameters)
            {
                return obj;
            }
            var props = _metaCache.GetOrAdd(obj.GetType(), static t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetCustomAttribute<ComputedAttribute>() == null).ToArray());
            var dp = new DynamicParameters();
            foreach (var prop in props)
            {
                var value = prop.GetValue(obj);
                dp.Add(prop.Name, value, value == null && prop.PropertyType == typeof(byte[]) ? DbType.Binary : TypeOf(value));   // 空的二进制不写明类型会按字符传，库不收
            }
            return dp;
        }

        public ISchema<T> From<T>()
             where T : IEntity 
            => From<T>(null);

        public ISchema<T> From<T>(string name = null)
             where T : IEntity
        {
            var key = name ?? typeof(T).Name;
            if (_cache.ContainsKey(key))
            {
                return _cache[key] as ISchema<T>;
            }
            else
            {
                var schema = new MssqlDapperSchema<T>(this, name);
                _cache.Add(key, schema);
                return schema;
            }
        }

        public ISchema<T1, T2> From<T1, T2>()
             where T1 : IEntity
             where T2 : IEntity 
            => From<T1, T2>(null, null);

        public ISchema<T1, T2> From<T1, T2>(string name1 = null, string name2 = null)
             where T1 : IEntity
             where T2 : IEntity
        {
            var key = $"{name1 ?? typeof(T1).Name}&{name2 ?? typeof(T2).Name}";
            if (_cache.ContainsKey(key))
            {
                return _cache[key] as ISchema<T1, T2>;
            }
            else
            {
                var schema = new MssqlDapperSchema<T1, T2>(this, name1, name2);
                _cache.Add(key, schema);
                return schema;
            }
        }

        public ISchema<T1, T2, T3> From<T1, T2, T3>()
             where T1 : IEntity
             where T2 : IEntity
             where T3 : IEntity
            => From<T1, T2, T3>(null, null, null);

        public ISchema<T1, T2, T3> From<T1, T2, T3>(string name1 = null, string name2 = null, string name3 = null)
             where T1 : IEntity
             where T2 : IEntity
             where T3 : IEntity
        {
            var key = $"{name1 ?? typeof(T1).Name}&{name2 ?? typeof(T2).Name}&{name3 ?? typeof(T3).Name}";
            if (_cache.ContainsKey(key))
            {
                return _cache[key] as ISchema<T1, T2, T3>;
            }
            else
            {
                var schema = new MssqlDapperSchema<T1, T2, T3>(this, name1, name2, name3);
                _cache.Add(key, schema);
                return schema;
            }
        }

        string IDbConnection.ConnectionString
        {
            get => Connection.ConnectionString;
            set => Connection.ConnectionString = value;
        }

        int IDbConnection.ConnectionTimeout => Connection.ConnectionTimeout;

        string IDbConnection.Database => Connection.Database;

        ConnectionState IDbConnection.State => Connection.State;

        IDbTransaction IDbConnection.BeginTransaction() => Transaction = Connection.BeginTransaction();

        IDbTransaction IDbConnection.BeginTransaction(IsolationLevel il) => Transaction = Connection.BeginTransaction(il);

        void IDbConnection.ChangeDatabase(string databaseName) => Connection.ChangeDatabase(databaseName);

        void IDbConnection.Close() => Connection.Close();

        IDbCommand IDbConnection.CreateCommand() => Connection.CreateCommand();

        void IDbConnection.Open() => Connection.Open();

        void IDisposable.Dispose() => Connection.Dispose();
    }
}
