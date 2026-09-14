using AutoMapper;
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Utilities;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 基础信息查询服务实现
    /// </summary>
    public sealed class BasicService(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : IBasicService
    {
        /*
         * 实现 Kean.Application.Query.Interfaces.IBasicService.GetRoleCount 方法
         */
        public async Task<int> GetRoleCount(string name)
        {
            return (int)(await GetRoleSchema(name)
                .Single(r => new { Count = Function.Count(r.ROLE_ID) }))
                .Count;
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IBasicService.GetRoleList 方法
         */
        public async Task<IEnumerable<Role>> GetRoleList(string name, string sort, int? offset, int? limit)
        {
            return mapper.Map<IEnumerable<Role>>(await GetRoleSchema(name)
                .Sort<T_SYS_ROLE, Role>(sort, mapper)
                .Page(offset, limit)
                .Select());
        }

        /*
         * 组织 GetRole 相关方法的条件
         */
        private ISchema<T_SYS_ROLE> GetRoleSchema(string name)
        {
            var schema = database.From<T_SYS_ROLE>();
            if (name != null)
            {
                schema = schema.Where(r => r.ROLE_NAME.Contains(name));
            }
            return schema;
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IBasicService.GetRoleMenuPermission 方法
         */
        public async Task<(Tree<Menu> Menu, IEnumerable<int> Permission)> GetRoleMenuPermission(int id)
        {
            var menu = new Tree<Menu>(mapper.Map<IEnumerable<Menu>>(await database.From<T_SYS_MENU>()
                .OrderBy(m => m.MENU_ORDER, Infrastructure.Database.Order.Ascending)
                .OrderBy(m => m.MENU_ID, Infrastructure.Database.Order.Ascending)
                .Where(m => m.MENU_FLAG == true)
                .Select()), "Id", "Parent");
            var permission = (await database.From<T_SYS_ROLE_MENU>()
                .Where(r => r.ROLE_ID == id)
                .Select(r => new { r.MENU_ID }))
                .Select(r =>
                {
                    int menuId = r.MENU_ID;
                    return menuId;
                });
            return (menu, permission);
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IBasicService.GetUserCount 方法
         */
        public async Task<int> GetUserCount(string name, string account, int? role)
        {
            return (int)(await GetUserSchema(name, account, role)
                .Single(u => new { Count = Function.Count(u.USER_ID) }))
                .Count;
        }

        /*
         * 实现 Kean.Application.Query.Interfaces.IBasicService.GetUserList 方法
         */
        public async Task<IEnumerable<User>> GetUserList(string name, string account, int? role, string sort, int? offset, int? limit)
        {
            var schema = GetUserSchema(name, account, role)
                .Sort<T_SYS_USER, User>(sort, mapper)
                .Page(offset, limit);
            return (await schema.Select())
                .Select(async u =>
                {
                    var user = mapper.Map<User>(u);
                    var roles = database.From<T_SYS_USER_ROLE>().Where(r => r.USER_ID == user.Id).Query(r => r.ROLE_ID);
                    user.Role = mapper.Map<IEnumerable<Role>>(await database.From<T_SYS_ROLE>().Where(r => roles.Contains(r.ROLE_ID)).Select());
                    return user;
                })
                .Select(t => t.Result);
        }

        /*
         * 组织 GetUser 相关方法的条件
         */
        private ISchema<T_SYS_USER> GetUserSchema(string name, string account, int? role)
        {
            var schema = database.From<T_SYS_USER>().Where(u => u.USER_ID > 0);
            if (role.HasValue)
            {
                var query = database.From<T_SYS_USER_ROLE>().Where(r => r.ROLE_ID == role.Value).Query(r => r.USER_ID);
                schema = schema.Where(u => query.Contains(u.USER_ID));
            }
            if (name != null)
            {
                schema = schema.Where(u => u.USER_NAME.Contains(name));
            }
            if (account != null)
            {
                schema = schema.Where(u => u.USER_ACCOUNT.Contains(account));
            }
            return schema;
        }
    }
}
