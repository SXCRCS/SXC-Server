using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.NoSql.Repository.Default;
using Kean.Infrastructure.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 会话仓库
    /// </summary>
    public class SessionRepository(
        IDefaultRedis redis // 默认 Redis
    ) : Domain.Identity.Repositories.ISessionRepository
    {
        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.LoadKeys 方法
         */
        public async Task<IEnumerable<string>> LoadKeys()
        {
            var identities = await redis.Hash["identity:index"].Range();
            if (identities.Count > 0)
            {
                var details = await redis.Batch(batch => batch.Execute([.. identities.Select(i => redis.Hash[$"identity:{i.Key}"].Range())]));
                return details.SelectMany(d => d.Keys).Where(k => k.StartsWith("session_")).Select(k => k[8..]);
            }
            else
            {
                return [];
            }
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.CreateSession 方法
         */
        public async Task CreateSession(string key, int identity)
        {
            var timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            await redis.Hash["identity:index"].Set(identity.ToString(), timestamp);
            await redis.Hash[$"identity:{identity}"].Set($"session_{key}", timestamp);
            await redis.Hash[$"session:{key}"].Set("identity", identity.ToString());
            await redis.Hash[$"session:{key}"].Set("timestamp", timestamp);
            var super = await redis.Hash["param"].Get("super_user");
            if (super != null)
            {
                var user = JsonHelper.Deserialize<T_SYS_USER>(super);
                if (identity == user.USER_ID)
                {
                    await redis.Hash[$"identity:{identity}"].Set("tag", "super");
                }
            }
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.UpdateSession 方法
         */
        public async Task UpdateSession(string key)
        {
            await redis.Hash[$"session:{key}"].Set("timestamp", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.RemoveSession 方法
         */
        public async Task RemoveSession(string key)
        {
            var identity = await redis.Hash[$"session:{key}"].Get("identity");
            await redis.Hash[$"identity:{identity}"].Set($"session_{key}", null);
            await redis.String[$"session:{key}"].Set(null);
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.IsTimeout 方法
         */
        public async Task<bool> IsTimeout(string key)
        {
            if (DateTime.TryParse(await redis.Hash[$"session:{key}"].Get("timestamp"), out var timestamp))
            {
                if (int.TryParse(await redis.Hash["param"].Get("session_timeout"), out var timeout) && timeout > 0)
                {
                    return DateTime.Now.Subtract(timestamp).TotalMinutes > timeout;
                }
                else
                {
                    return false;
                }
            }
            else
            {
                return true;
            }
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.IsPasswordInitial 方法
         */
        public async Task<bool> IsPasswordInitial(string key)
        {
            var identity = await redis.Hash[$"session:{key}"].Get("identity");
            return await redis.Hash[$"identity:{identity}"].Get("password_initial") != "0";
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.IsPasswordExpired 方法
         */
        public async Task<bool> IsPasswordExpired(string key)
        {
            var identity = await redis.Hash[$"session:{key}"].Get("identity");
            return DateTime.TryParse(await redis.Hash[$"identity:{identity}"].Get("password_expired"), out var expired) && DateTime.Now > expired;
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.HasPermission 方法
         */
        public async Task<IEnumerable<string>> HasPermission(string key, string url)
        {
            var identity = await redis.Hash[$"session:{key}"].Get("identity");
            var hash = redis.Hash[$"identity:{identity}"];
            var version = await hash.Get("url_version");
            var permission = await hash.Get($"url_{url}");
            return permission?.StartsWith($"{version}:") == true ?
                (permission = permission[(permission.IndexOf(':') + 1)..]) == string.Empty ? [] : permission.Split(',') :
                null;
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.GetIdentity 方法
         */
        public async Task<int?> GetIdentity(string key)
        {
            if (int.TryParse(await redis.Hash[$"session:{key}"].Get("identity"), out var identity))
            {
                return identity;
            }
            else
            {
                return null;
            }
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.GetConflicts 方法
         */
        public async Task<IEnumerable<string>> GetConflicts(string key)
        {
            if (await redis.Hash["param"].Get("session_mode") == "Single" && int.TryParse(await redis.Hash[$"session:{key}"].Get("identity"), out var identity))
            {
                return (await redis.Hash[$"identity:{identity}"].Range())
                    .Where(s => s.Key != $"session_{key}" && s.Key.StartsWith("session_"))
                    .Select(s => s.Key[8..]);
            }
            else
            {
                return null;
            }
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.GetConnection 方法
         */
        public Task<string> GetConnection(string key)
        {
            return redis.Hash[$"session:{key}"].Get("connection");
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.RegisterConnection 方法
         */
        public async Task<bool> RegisterConnection(string key, string id)
        {
            var hash = redis.Hash[$"session:{key}"];
            if (await hash.Get("identity") == null)
            {
                return false;
            }
            else
            {
                await hash.Set("connection", id);
                return true;
            }
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.ISessionRepository.UnregisterConnection 方法
         */
        public async Task<bool> UnregisterConnection(string key, string id)
        {
            var hash = redis.Hash[$"session:{key}"];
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
