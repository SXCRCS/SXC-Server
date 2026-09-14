using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.NoSql.Repository.Default;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 参数仓库
    /// </summary>
    public class ParamRepository(
        IDefaultDb database,    // 默认数据库
        IDefaultRedis redis     // 默认 Redis
    ) : Domain.App.Repositories.IParamRepository
    {
        /*
         * 实现 Kean.Domain.App.Repositories.IParamRepository.LoadAll 方法
         */
        public async Task LoadAll()
        {
            var @params = await database.From<T_SYS_PARAM>().Select();
            await redis.Batch(batch =>
            {
                var hash = batch.Hash["param"];
                return batch.Execute([.. @params.Select(p => hash.Set(p.PARAM_KEY, p.PARAM_VALUE))]);
            });
        }

        /*
         * 实现 Kean.Domain.App.Repositories.IParamRepository.GetValidation 方法
         */
        public async Task<string> GetValidation(string key)
        {
            return (await database.From<T_SYS_PARAM>()
                .Where(p => p.PARAM_KEY == key)
                .Single(p => new { p.PARAM_VALID }))?
                .PARAM_VALID;
        }

        /*
         * 实现 Kean.Domain.App.Repositories.IParamRepository.GetValue 方法
         */
        public async Task<string> GetValue(string key)
        {
            return await redis.Hash["param"].Get(key);
        }

        /*
         * 实现 Kean.Domain.App.Repositories.IParamRepository.SetValue 方法
         */
        public async Task SetValue(string key, string value)
        {
            if (await database.From<T_SYS_PARAM>()
                .Where(p => p.PARAM_KEY == key)
                .Update(new
                {
                    PARAM_VALUE = value,
                    UPDATE_TIME = DateTime.Now
                }) > 0)
            {
                await redis.Hash["param"].Set(key, value);
            }
        }
    }
}
