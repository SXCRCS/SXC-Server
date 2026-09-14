using AutoMapper;
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 消息查询服务实现
    /// </summary>
    public sealed class MessageService(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : IMessageService
    {
        /*
         * 实现 Kean.Application.Query.Interfaces.IMessageService.GetCount 方法
         */
        public async Task<int> GetCount(int userId, string subject, string source, DateTime? start, DateTime? end, bool? flag)
        {
            int? sourceId = null;
            if (!string.IsNullOrWhiteSpace(source))
            {
                sourceId = (await database.From<T_SYS_USER>().Where(u => u.USER_NAME == source).Single(u => new { u.USER_ID }))?.USER_ID;
                if (!sourceId.HasValue)
                {
                    return 0;
                }
            }
            var schema = database.From<T_SYS_USER_MESSAGE>()
                .Where(m => m.MESSAGE_TARGET == userId);
            if (subject != null)
            {
                schema = schema.Where(m => m.MESSAGE_SUBJECT.Contains(subject));
            }
            if (sourceId.HasValue)
            {
                schema = schema.Where(m => m.MESSAGE_SOURCE == sourceId.Value);
            }
            if (start.HasValue)
            {
                schema = schema.Where(m => m.MESSAGE_TIME >= start.Value);
            }
            if (end.HasValue)
            {
                schema = schema.Where(m => m.MESSAGE_TIME <= end.Value.AddDays(1));
            }
            if (flag.HasValue)
            {
                schema = schema.Where(m => m.MESSAGE_FLAG == flag.Value);
            }
            return (int)(await schema.Single(m => new { Count = Function.Count(m.MESSAGE_ID) })).Count;
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IMessageService.GetList 方法
         */
        public async Task<IEnumerable<Message>> GetList(int userId, string subject, string source, DateTime? start, DateTime? end, bool? flag, int? offset, int? limit)
        {
            var schema = database.From<T_SYS_USER_MESSAGE, T_SYS_USER>()
                .Join(Join.Left, (m, u) => m.MESSAGE_SOURCE == u.USER_ID)
                .Where((m, u) => m.MESSAGE_TARGET == userId)
                .OrderBy((m, u) => m.MESSAGE_TIME, Infrastructure.Database.Order.Descending);
            if (subject != null)
            {
                schema = schema.Where((m, _) => m.MESSAGE_SUBJECT.Contains(subject));
            }
            if (source != null)
            {
                schema = schema.Where((_, u) => u.USER_NAME == source);
            }
            if (start.HasValue)
            {
                schema = schema.Where((m, _) => m.MESSAGE_TIME >= start.Value);
            }
            if (end.HasValue)
            {
                schema = schema.Where((m, _) => m.MESSAGE_TIME <= end.Value.AddDays(1));
            }
            if (flag.HasValue)
            {
                schema = schema.Where((m, _) => m.MESSAGE_FLAG == flag.Value);
            }
            if (offset.HasValue)
            {
                schema = schema.Skip(offset.Value);
            }
            if (limit.HasValue)
            {
                schema = schema.Take(limit.Value);
            }
            return mapper.Map<IEnumerable<Message>>(await schema.Select((m, u) => new
            {
                m.MESSAGE_ID,
                m.MESSAGE_TIME,
                m.MESSAGE_SUBJECT,
                m.MESSAGE_CONTENT,
                m.MESSAGE_FLAG,
                u.USER_ID,
                u.USER_NAME,
                u.USER_AVATAR
            }));
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IMessageService.GetItem 方法
         */
        public async Task<Message> GetItem(int userId, int messageId)
        {
            return mapper.Map<Message>(await database.From<T_SYS_USER_MESSAGE, T_SYS_USER>()
                .Join(Join.Left, (m, u) => m.MESSAGE_SOURCE == u.USER_ID)
                .Where((m, u) => m.MESSAGE_ID == messageId && m.MESSAGE_TARGET == userId)
                .Single((m, u) => new
                {
                    m.MESSAGE_ID,
                    m.MESSAGE_TIME,
                    m.MESSAGE_SUBJECT,
                    m.MESSAGE_CONTENT,
                    m.MESSAGE_FLAG,
                    u.USER_ID,
                    u.USER_NAME,
                    u.USER_AVATAR
                }));
        }
    }
}
