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
        private sealed record TypeMeta(bool HasDateTime, (PropertyInfo Prop, bool IsDateTime)[] Props);
        private static readonly ConcurrentDictionary<Type, TypeMeta> _metaCache = new();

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

        internal Task<int> ExecuteAsync(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.ExecuteAsync(sql, NormalizeParam(param), transaction ?? Transaction, CommandTimeout);

        internal Task<object> ExecuteScalarAsync(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.ExecuteScalarAsync(sql, NormalizeParam(param), transaction ?? Transaction, CommandTimeout);

        internal Task<TResult> ExecuteScalarAsync<TResult>(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.ExecuteScalarAsync<TResult>(sql, NormalizeParam(param), transaction ?? Transaction, CommandTimeout);

        internal Task<IEnumerable<TRow>> QueryAsync<TRow>(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.QueryAsync<TRow>(sql, NormalizeParam(param), transaction ?? Transaction, CommandTimeout);

        internal Task<IEnumerable<dynamic>> QueryAsync(string sql, object param = null, IDbTransaction transaction = null) =>
            Connection.QueryAsync<dynamic>(sql, NormalizeParam(param), transaction ?? Transaction, CommandTimeout);

        private static object NormalizeParam(object param)
        {
            if (param == null)
            {
                return null;
            }
            if (param is Parameters ps)
            {
                bool hasDateTime = false;
                foreach (var kv in ps)
                {
                    if (kv.Value is DateTime)
                    {
                        hasDateTime = true;
                        break;
                    }
                }
                if (!hasDateTime)
                {
                    return ps;
                }
                var dp = new DynamicParameters();
                foreach (var kv in ps)
                {
                    if (kv.Value is DateTime dt)
                    {
                        dp.Add(kv.Key, dt, DbType.DateTime2);
                    }
                    else
                    {
                        dp.Add(kv.Key, kv.Value);
                    }
                }
                return dp;
            }
            if (param is DynamicParameters)
            {
                return param;
            }
            if (param is IEnumerable<KeyValuePair<string, object>> kvs)
            {
                var dp = new DynamicParameters();
                foreach (var kv in kvs)
                {
                    if (kv.Value is DateTime dt)
                    {
                        dp.Add(kv.Key, dt, DbType.DateTime2);
                    }
                    else
                    {
                        dp.Add(kv.Key, kv.Value);
                    }
                }
                return dp;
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

        private static object NormalizeSingleObject(object obj)
        {
            if (obj == null || obj is DynamicParameters)
            {
                return obj;
            }
            var meta = _metaCache.GetOrAdd(obj.GetType(), static t =>
            {
                var props = t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.CanRead && p.GetCustomAttribute<ComputedAttribute>() == null)
                    .Select(p => (Prop: p, IsDateTime: (Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType) == typeof(DateTime)))
                    .ToArray();
                return new TypeMeta(props.Any(p => p.IsDateTime), props);
            });
            if (!meta.HasDateTime)
            {
                return obj;
            }
            var dp = new DynamicParameters();
            foreach (var (prop, isDateTime) in meta.Props)
            {
                var val = prop.GetValue(obj);
                if (isDateTime)
                {
                    dp.Add(prop.Name, val, DbType.DateTime2);
                }
                else
                {
                    dp.Add(prop.Name, val);
                }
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
