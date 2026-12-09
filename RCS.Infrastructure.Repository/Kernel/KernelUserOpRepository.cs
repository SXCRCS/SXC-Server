using AutoMapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：内核人工操作记录仓储（IKernelUserOpRepository，线 E-4）：Scoped 仓储，基于 IDefaultDb + AutoMapper【迁移方案§2.3.12 E-4】
    /// </summary>
    public sealed class KernelUserOpRepository : IKernelUserOpRepository
    {
        private readonly IMapper _mapper;
        private readonly IDefaultDb _database;

        public KernelUserOpRepository(IMapper mapper, IDefaultDb database, KernelOptions options)
        {
            _mapper = mapper;
            _database = database;
            _database.CommandTimeout = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);
        }

        /// <summary>检查指定操作号是否已存在</summary>
        public async Task<bool> ExistsAsync(string siteId, Guid operationId)
        {
            var row = await _database.From<wcs_user_op>()
                .Where(u => u.site_id == siteId && u.operation_id == operationId)
                .Single()
                .ConfigureAwait(false);
            return row != null;
        }

        /// <summary>插入一条人工操作记录</summary>
        public async Task InsertAsync(KernelUserOpRowModel model)
        {
            await _database.From<wcs_user_op>()
                .Add(_mapper.Map<wcs_user_op>(model))
                .ConfigureAwait(false);
        }
    }
}
