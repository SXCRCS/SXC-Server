using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 日志仓库
    /// </summary>
    public class LogRepository(
        IDefaultDb database // 默认数据库
    ) : Domain.App.Repositories.ILogRepository
    {
        /*
         * 实现 Kean.Domain.App.Repositories.IParamRepository.Write 方法
         */
        public async Task Write(DateTime time, string message, int? identity, string ip, string request, string data)
        {
            var timestamp = DateTime.Now;
            await database.From<T_SYS_LOG>().Add(new()
            {
                LOG_TIME = time,
                LOG_MSG = message,
                LOG_USER = identity,
                LOG_IP = ip,
                LOG_REQ = request,
                LOG_DATA = data,
                CREATE_TIME = timestamp,
                UPDATE_TIME = timestamp
            });
        }
    }
}
