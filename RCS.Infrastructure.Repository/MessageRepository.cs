using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.NoSql.Repository.Default;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 消息仓库
    /// </summary>
    public class MessageRepository(
        IDefaultDb database,    // 默认数据库
        IDefaultRedis redis     // 默认 Redis
    ) : Domain.Message.Repositories.IMessageRepository
    {
        /*
         * 实现 Kean.Domain.Message.Repositories.IMessageRepository.SendMessage 方法
         */
        public async Task<bool> SendMessage(string subject, string content, int source, int target, DateTime time)
        {
            // 数据库异常（含死锁）原样冒泡给 CommandBus：死锁走重试、其它异常回滚并抛给调用方，不再吞成 false 当业务失败
            var row = await database.From<T_SYS_USER_MESSAGE>()
                .Add(new()
                {
                    MESSAGE_TIME = time,
                    MESSAGE_SOURCE = source,
                    MESSAGE_TARGET = target,
                    MESSAGE_SUBJECT = subject,
                    MESSAGE_CONTENT = content,
                    MESSAGE_FLAG = false,
                    CREATE_TIME = time,
                    UPDATE_TIME = time
                });
            return row != null;
        }

        /*
         * 实现 Kean.Domain.Message.Repositories.IMessageRepository.MarkMessage 方法
         */
        public Task MarkMessage(int userId, int messageId, bool flag)
        {
            return database.From<T_SYS_USER_MESSAGE>()
                .Where(m => m.MESSAGE_ID == messageId && m.MESSAGE_TARGET == userId)
                .Update(new
                {
                    MESSAGE_FLAG = flag,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Message.Repositories.IMessageRepository.DeleteMessage 方法
         */
        public Task DeleteMessage(int userId, int messageId)
        {
            return database.From<T_SYS_USER_MESSAGE>()
                .Where(m => m.MESSAGE_ID == messageId && m.MESSAGE_TARGET == userId)
                .Delete();
        }

        /*
         * 实现 Kean.Domain.Message.Repositories.IMessageRepository.GetConnections 方法
         */
        public async Task<IEnumerable<string>> GetConnections(int userId)
        {
            var sessions = (await redis.Hash[$"identity:{userId}"].Range())
                .Where(i => i.Key.StartsWith("session_"));
            return sessions.Any() ?
                await redis.Batch(batch => batch.Execute([.. sessions.Select(s => batch.Hash[$"session:{s.Key[8..]}"].Get("message"))])) :
                [];
        }

        /*
         * 实现 Kean.Domain.Message.Repositories.IMessageRepository.RegisterConnection 方法
         */
        public async Task<bool> RegisterConnection(string session, string id)
        {
            var hash = redis.Hash[$"session:{session}"];
            if (await hash.Get("identity") == null)
            {
                return false;
            }
            else
            {
                await hash.Set("message", id);
                return true;
            }
        }

        /*
         * 实现 Kean.Domain.Message.Repositories.IMessageRepository.UnregisterConnection 方法
         */
        public async Task<bool> UnregisterConnection(string session, string id)
        {
            var hash = redis.Hash[$"session:{session}"];
            if (await hash.Get("identity") == null || await hash.Get("connection") != id)
            {
                return false;
            }
            else
            {
                await hash.Set("connection", null);
                return true;
            }
        }
    }
}
