using AutoMapper;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 内核人工操作记录仓库
    /// </summary>
    public class KernelUserOpRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<KernelUserOpRepository> logger
    ) : Domain.Kernel.Repositories.IKernelUserOpRepository
    {
        /// <summary>检查指定操作号是否已存在</summary>
        public async Task<bool> ExistsAsync(string siteId, Guid operationId)
        {
            var row = await database.From<wcs_user_op>()
                .Where(u => u.site_id == siteId && u.operation_id == operationId)
                .Single()
                .ConfigureAwait(false);
            return row != null;
        }

        /// <summary>插入一条人工操作记录</summary>
        public async Task InsertAsync(WcsUserOpModel model)
        {
            logger.LogDebug("插入人工操作记录 {OperationId}", model.operation_id);
            await database.From<wcs_user_op>()
                .Add(mapper.Map<wcs_user_op>(model))
                .ConfigureAwait(false);
        }
    }
}
