using AutoMapper;
using Kean.Domain.Basic.Models;
using Kean.Domain.Identity.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.NoSql.Repository.Default;
using Kean.Infrastructure.Utilities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 用户仓库
    /// </summary>
    public class UserRepository(
        IMapper mapper,         // 模型映射
        IDefaultDb database,    // 默认数据库
        IDefaultRedis redis     // 默认 Redis
    ) : Domain.Identity.Repositories.IUserRepository,
        Domain.Basic.Repositories.IUserRepository
    {
        #region Kean.Domain.Identity.Repositories.IUserRepository 接口实现部分

        /*
         * 根据给定的用户信息判断该用户是否是超级用户，并获取完整的超级用户信息
         */
        private async Task<T_SYS_USER> Super(Func<T_SYS_USER, bool> func)
        {
            var json = await redis.Hash["param"].Get("super_user");
            var super = json == null ? null : JsonHelper.Deserialize<T_SYS_USER>(json);
            return super != null && func(super) ? super : null;
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.IUserRepository.GetIdentity 方法
         */
        public async Task<int?> GetIdentity(string account, Password password)
        {
            return ((await Super(u => u.USER_ACCOUNT == account && u.USER_PASSWORD == password.CipherText)) ??
                (await database.From<T_SYS_USER>()
                .Where(u => u.USER_ACCOUNT == account && u.USER_PASSWORD == password.CipherText)
                .Single()))?
                .USER_ID;
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.IUserRepository.PasswordInitial 方法
         */
        public async Task<bool?> PasswordInitial(int id)
        {
            var param = redis.Hash["param"];
            var identity = redis.Hash[$"identity:{id}"];
            if (await param.Get("password_initial") == "Enable")
            {
                var @default = await param.Get("default_password");
                var password = (await database.From<T_SYS_USER>()
                    .Where(u => u.USER_ID == id)
                    .Single())?
                    .USER_PASSWORD;
                if (password == (@default == null ? null : new Password(@default)))
                {
                    await identity.Set("password_initial", "0");
                    return false;
                }
                else
                {
                    await identity.Set("password_initial", "1");
                    return true;
                }
            }
            else
            {
                await identity.Set("password_initial", null);
                return null;
            }
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.IUserRepository.PasswordExpired 方法
         */
        public async Task<DateTime?> PasswordExpired(int id)
        {
            var param = redis.Hash["param"];
            var identity = redis.Hash[$"identity:{id}"];
            if (int.TryParse(await param.Get("password_timeout"), out int days) && days > 0)
            {
                var date = (await database.From<T_SYS_USER>()
                    .Where(u => u.USER_ID == id).Single())?
                    .USER_PASSWORD_TIME?.AddDays(days);
                await identity.Set("password_expired", date?.ToString("yyyy-MM-dd HH:mm:ss"));
                return date;
            }
            else
            {
                await identity.Set("password_expired", null);
                return null;
            }
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.IUserRepository.VerifyPassword 方法
         */
        public async Task<bool> VerifyPassword(int id, Password password)
        {
            return ((await Super(u => u.USER_ID == id)) ??
                (await database.From<T_SYS_USER>()
                .Where(u => u.USER_ID == id)
                .Single()))?
                .USER_PASSWORD == password;
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.IUserRepository.ModifyPassword 方法
         */
        public async Task<bool> ModifyPassword(int id, Password password)
        {
            var param = redis.Hash["param"];
            var identity = redis.Hash[$"identity:{id}"];
            var pattern = await param.Get("password_format");
            if ((pattern != null && !Regex.IsMatch(password.ClearText, pattern)) ||
                (await param.Get("password_initial") == "Enable" && await param.Get("default_password") == password.ClearText))
            {
                return false;
            }
            var super = await Super(s => s.USER_ID == id);
            var timestamp = DateTime.Now;
            if (super != null)
            {
                super.USER_PASSWORD = password.CipherText;
                var json = JsonHelper.Serialize(super);
                await database.From<T_SYS_PARAM>()
                    .Where(p => p.PARAM_KEY == "super_user")
                    .Update(new
                    {
                        PARAM_VALUE = json,
                        UPDATE_TIME = timestamp
                    });
                await param.Set("super_user", json);
            }
            else
            {
                await database.From<T_SYS_USER>()
                    .Where(u => u.USER_ID == id)
                    .Update(new
                    {
                        USER_PASSWORD = password.CipherText,
                        USER_PASSWORD_TIME = timestamp,
                        UPDATE_TIME = timestamp
                    });
            }
            return true;
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.IUserRepository.ModifyAvatar 方法
         */
        public async Task<bool> ModifyAvatar(int id, string avatar)
        {
            var super = await Super(s => s.USER_ID == id);
            if (super != null)
            {
                super.USER_AVATAR = avatar;
                var json = JsonHelper.Serialize(super);
                await database.From<T_SYS_PARAM>()
                    .Where(p => p.PARAM_KEY == "super_user")
                    .Update(new
                    {
                        PARAM_VALUE = json,
                        UPDATE_TIME = DateTime.Now
                    });
                await redis.Hash["param"].Set("super_user", json);
            }
            else
            {
                await database.From<T_SYS_USER>()
                    .Where(u => u.USER_ID == id)
                    .Update(new
                    {
                        USER_AVATAR = avatar,
                        UPDATE_TIME = DateTime.Now
                    });
            }
            return true;
        }

        /*
         * 实现 Kean.Domain.Identity.Repositories.IUserRepository.MenuPermission 方法
         */
        public async Task<IDictionary<string, IEnumerable<string>>> MenuPermission(int id)
        {
            var menu = await database.From<T_SYS_MENU>()
                .Where(m => m.MENU_FLAG == true)
                .OrderBy(m => m.MENU_ID, Order.Ascending)
                .Select();
            if (await Super(s => s.USER_ID == id) == null)
            {
                menu = menu.IntersectBy(
                    (await database.From<T_SYS_ROLE_MENU, T_SYS_USER_ROLE>()
                        .Join(Join.Inner, (rm, ur) => rm.ROLE_ID == ur.ROLE_ID && ur.USER_ID == id)
                        .Select((rm, _) => new { rm.MENU_ID }))
                        .Select(r => r.MENU_ID),
                    m => m.MENU_ID);
            }
            var result = menu.Where(m => m.MENU_TYPE == "Menu" && m.MENU_PARAM != null)
                .ToDictionary(m => m.MENU_PARAM = HttpUtility.UrlEncode(m.MENU_PARAM), _ => new List<string>());
            if (result.Count > 0)
            {
                var map = menu.ToDictionary(m => m.MENU_ID, m => m);
                foreach (var item in menu.Where(m => m.MENU_TYPE == "UI"))
                {
                    if (result.TryGetValue(map[item.MENU_PARENT_ID].MENU_PARAM, out var ui))
                    {
                        ui.Add(item.MENU_PARAM);
                    }
                }
            }
            // 一个菜单都没有也要换版本号，以前记下的权限才作废
            var identity = redis.Hash[$"identity:{id}"];
            var version = (int.TryParse(await identity.Get("url_version"), out var i) ? ++i : 0).ToString();
            await identity.Set("url_version", version);
            await redis.Batch(batch => batch.Execute([.. result.Select(i => identity.Set($"url_{i.Key}", $"{version}:{string.Join(',', i.Value)}"))]));
            return result.ToDictionary(i => i.Key, i => i.Value as IEnumerable<string>);
        }

        #endregion

        #region Kean.Domain.Basic.Repositories.IUserRepository 接口实现部分

        /*
         * 实现 Kean.Domain.Basic.Repositories.IUserRepository.IsExist 方法
         */
        public async Task<bool> IsExist(int id)
        {
            return (await database.From<T_SYS_USER>()
                .Where(r => r.USER_ID == id)
                .Single(r => new { Count = Function.Count(r.USER_ID) })).Count > 0;
        }

        /*
         * 实现 Kean.Domain.Basic.Repositories.IUserRepository.IsNameExist 方法
         */
        public async Task<bool> IsNameExist(string name, int? igrone)
        {
            var schema = database.From<T_SYS_USER>().Where(r => r.USER_NAME == name);
            if (igrone.HasValue)
            {
                schema = schema.Where(r => r.USER_ID != igrone.Value);
            }
            return (await schema.Single(r => new { Count = Function.Count(r.USER_ID) })).Count > 0;
        }

        /*
         * 实现 Kean.Domain.Basic.Repositories.IUserRepository.IsAccountExist 方法
         */
        public async Task<bool> IsAccountExist(string account, int? igrone)
        {
            var schema = database.From<T_SYS_USER>().Where(r => r.USER_ACCOUNT == account);
            if (igrone.HasValue)
            {
                schema = schema.Where(r => r.USER_ID != igrone.Value);
            }
            return (await schema.Single(r => new { Count = Function.Count(r.USER_ID) })).Count > 0;
        }

        /*
         * 实现 Kean.Domain.Basic.Repositories.IUserRepository.Create 方法
         */
        public async Task<int> Create(User user, Func<string, Task<string>> encode)
        {
            var timestamp = DateTime.Now;
            var entity = mapper.Map<T_SYS_USER>(user);
            entity.USER_PASSWORD = await encode(await redis.Hash["param"].Get("default_password"));
            entity.USER_PASSWORD_TIME = timestamp;
            entity.CREATE_TIME = timestamp;
            entity.UPDATE_TIME = timestamp;
            var id = await database.From<T_SYS_USER>().Add(entity);
            if (id != null && user.Role != null)
            {
                foreach (var item in user.Role)
                {
                    if ((await database.From<T_SYS_ROLE>()
                        .Where(r => r.ROLE_ID == item)
                        .Single(r => new { Count = Function.Count(r.ROLE_ID) }))
                        .Count > 0)
                    {
                        await database.From<T_SYS_USER_ROLE>().Add(new()
                        {
                            USER_ID = Convert.ToInt32(id),
                            ROLE_ID = item,
                            CREATE_TIME = timestamp,
                            UPDATE_TIME = timestamp
                        });
                    }
                }
            }
            return Convert.ToInt32(id);
        }

        /*
         * 实现 Kean.Domain.Basic.Repositories.IUserRepository.Modify 方法
         */
        public async Task Modify(User user)
        {
            var timestamp = DateTime.Now;
            await database.From<T_SYS_USER>().Where(u => u.USER_ID == user.Id).Update(new
            {
                USER_NAME = user.Name,
                USER_ACCOUNT = user.Account,
                UPDATE_TIME = timestamp
            });
            await database.From<T_SYS_USER_ROLE>().Where(r => r.USER_ID == user.Id).Delete();
            if (user.Role != null)
            {
                foreach (var item in user.Role)
                {
                    await database.From<T_SYS_USER_ROLE>().Add(new()
                    {
                        USER_ID = user.Id,
                        ROLE_ID = item,
                        CREATE_TIME = timestamp,
                        UPDATE_TIME = timestamp
                    });
                }
            }
        }

        /*
         * 实现 Kean.Domain.Basic.Repositories.IUserRepository.Delete 方法
         */
        public async Task Delete(int id)
        {
            await database.From<T_SYS_USER>()
                .Where(u => u.USER_ID == id)
                .Delete();
            await database.From<T_SYS_USER_ROLE>()
                .Where(r => r.USER_ID == id)
                .Delete();
        }

        /*
         * 实现 Kean.Domain.Basic.Repositories.IUserRepository.ResetPassword 方法
         */
        public async Task ResetPassword(int id, Func<string, Task<string>> encode)
        {
            var timestamp = DateTime.Now;
            await database.From<T_SYS_USER>()
                .Where(r => r.USER_ID == id)
                .Update(new
                {
                    USER_PASSWORD = await encode(await redis.Hash["param"].Get("default_password")),
                    USER_PASSWORD_TIME = timestamp,
                    UPDATE_TIME = timestamp
                });
        }

        /*
         * 实现 Kean.Domain.Basic.Repositories.IUserRepository.ClearSession 方法
         */
        public async Task ClearSession(int id)
        {
            var sessions = (await redis.Hash[$"identity:{id}"].Range()).Where(i => i.Key.StartsWith("session_")).Select(i => i.Key[8..]);
            await redis.Hash["identity:index"].Set(id.ToString(), null);
            await redis.String[$"identity:{id}"].Set(null);
            if (sessions.Any())
            {
                await redis.Batch(batch => batch.Execute([.. sessions.Select(s => batch.String[$"session:{s}"].Set(null))]));
            }
        }

        #endregion
    }
}
