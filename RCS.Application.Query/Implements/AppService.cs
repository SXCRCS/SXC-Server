using AutoMapper;
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.NoSql.Repository.Default;
using Kean.Infrastructure.Utilities;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 应用程序查询服务实现
    /// </summary>
    public sealed class AppService(
        IMapper mapper,         // 模型映射
        IDefaultDb database,    // 默认数据库
        IDefaultRedis redis     // 默认 Redis
    ) : IAppService
    {
        /*
         * 实现 Kean.Application.Query.Interfaces.IAppService.GetBlacklist 方法
         */
        public async Task<Blacklist> GetBlacklist(string address)
        {
            var cache = await redis.Hash["blacklist"].Get(address);
            var entity = cache == null ? null : JsonHelper.Deserialize<T_SYS_SECURITY>(cache);
            return mapper.Map<Blacklist>(entity);
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IAppService.GetParam 方法
         */
        public async Task<string> GetParam(string key)
        {
            return await redis.Hash["param"].Get(key);
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IAppService.GetEditableParam 方法
         */
        public async Task<string> GetEditableParam(string key)
        {
            var param = await database.From<T_SYS_PARAM>()
                .Where(p => p.PARAM_KEY == key)
                .Single(p => new { p.PARAM_VALUE, p.PARAM_VALID });
            return param?.PARAM_VALID == null ? null : param.PARAM_VALUE;
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IMessageService.GetLogCount 方法
         */
        public async Task<int> GetLogCount(string @operator, string ipAddress, string message, DateTime? start, DateTime? end)
        {
            int? userId = null;
            if (!string.IsNullOrWhiteSpace(@operator))
            {
                userId = (await database.From<T_SYS_USER>().Where(u => u.USER_NAME == @operator).Single(u => new { u.USER_ID }))?.USER_ID;
                if (!userId.HasValue)
                {
                    return 0;
                }
            }
            var schema = database.From<T_SYS_LOG>();
            if (userId.HasValue)
            {
                schema = schema.Where(l => l.LOG_USER == userId);
            }
            if (ipAddress != null)
            {
                schema = schema.Where(l => l.LOG_IP == ipAddress);
            }
            if (message != null)
            {
                schema = schema.Where(l => l.LOG_MSG.Contains(message));
            }
            if (start.HasValue)
            {
                schema = schema.Where(l => l.LOG_TIME >= start.Value);
            }
            if (end.HasValue)
            {
                schema = schema.Where(l => l.LOG_TIME <= end.Value.AddDays(1));
            }
            return (int)(await schema.Single(l => new { Count = Function.Count(l.LOG_ID) })).Count;
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IMessageService.GetLogList 方法
         */
        public async Task<IEnumerable<Log>> GetLogList(string @operator, string ipAddress, string message, DateTime? start, DateTime? end, int? offset, int? limit)
        {
            var schema = database.From<T_SYS_LOG, T_SYS_USER>()
                .Join(Join.Left, (l, u) => l.LOG_USER == u.USER_ID)
                .OrderBy((l, u) => l.LOG_TIME, Infrastructure.Database.Order.Descending);
            if (@operator != null)
            {
                schema = schema.Where((_, u) => u.USER_NAME == @operator);
            }
            if (ipAddress != null)
            {
                schema = schema.Where((l, _) => l.LOG_IP == ipAddress);
            }
            if (message != null)
            {
                schema = schema.Where((l, _) => l.LOG_MSG.Contains(message));
            }
            if (start.HasValue)
            {
                schema = schema.Where((l, _) => l.LOG_TIME >= start.Value);
            }
            if (end.HasValue)
            {
                schema = schema.Where((l, _) => l.LOG_TIME <= end.Value.AddDays(1));
            }
            if (offset.HasValue)
            {
                schema = schema.Skip(offset.Value);
            }
            if (limit.HasValue)
            {
                schema = schema.Take(limit.Value);
            }
            return mapper.Map<IEnumerable<Log>>(await schema.Select((l, u) => new
            {
                l.LOG_ID,
                l.LOG_TIME,
                l.LOG_IP,
                l.LOG_REQ,
                l.LOG_MSG,
                l.LOG_DATA,
                u.USER_ID,
                u.USER_NAME,
                u.USER_AVATAR
            }));
        }
    }
}
