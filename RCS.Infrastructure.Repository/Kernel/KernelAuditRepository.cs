using AutoMapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：内核审计 / 告警 / 旧系统日志持久化仓储（IKernelAuditRepository，线 B）：Scoped 仓储，基于 IDefaultDb + AutoMapper【迁移方案§2.3.5】
    /// </summary>
    public sealed class KernelAuditRepository : IKernelAuditRepository
    {
        private readonly IMapper _mapper;
        private readonly IDefaultDb _database;

        public KernelAuditRepository(IMapper mapper, IDefaultDb database, KernelOptions options)
        {
            _mapper = mapper;
            _database = database;
            _database.CommandTimeout = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);
        }

        /// <summary>查询场地当前写权令牌</summary>
        public async Task<long> GetFencingTokenAsync(string siteId)
        {
            var sr = await _database.From<site_runtime>()
                .Where(s => s.site_id == siteId)
                .Single()
                .ConfigureAwait(false);
            return sr?.fencing_token ?? 0L;
        }

        /// <summary>加更新范围锁检查审计幂等记录是否已存在</summary>
        public async Task<bool> AuditExistsForUpdateAsync(string siteId, Guid operationId, string kind)
        {
            var row = await _database.From<kernel_audit>()
                .Lock(Lock.UHoldLock)
                .Where(a => a.site_id == siteId && a.operation_id == operationId && a.kind == kind)
                .Single()
                .ConfigureAwait(false);
            return row != null;
        }

        /// <summary>插入一条内核审计记录</summary>
        public async Task InsertAuditAsync(KernelAuditRowModel model)
        {
            await _database.From<kernel_audit>()
                .Add(_mapper.Map<kernel_audit>(model))
                .ConfigureAwait(false);
        }

        /// <summary>插入一条车辆告警记录</summary>
        public async Task InsertAlarmAsync(VehicleAlarmRowModel model)
        {
            await _database.From<vehicle_alarm>()
                .Add(_mapper.Map<vehicle_alarm>(model))
                .ConfigureAwait(false);
        }

        /// <summary>插入一条旧系统日志记录</summary>
        public async Task InsertSysLogAsync(KernelSysLogRowModel model)
        {
            await _database.From<T_SYS_LOG>()
                .Add(_mapper.Map<T_SYS_LOG>(model))
                .ConfigureAwait(false);
        }
    }
}
