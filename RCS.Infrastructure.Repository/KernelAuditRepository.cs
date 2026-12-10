using AutoMapper;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 内核审计 / 告警 / 旧系统日志仓库
    /// </summary>
    public class KernelAuditRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<KernelAuditRepository> logger
    ) : Domain.Kernel.Repositories.IKernelAuditRepository
    {
        /// <summary>查询场地当前写权令牌</summary>
        public async Task<long> GetFencingTokenAsync(string siteId)
        {
            var sr = await database.From<site_runtime>()
                .Where(s => s.site_id == siteId)
                .Single()
                .ConfigureAwait(false);
            return sr?.fencing_token ?? 0L;
        }

        /// <summary>加更新范围锁检查审计幂等记录是否已存在</summary>
        public async Task<bool> AuditExistsForUpdateAsync(string siteId, Guid operationId, string kind)
        {
            var row = await database.From<kernel_audit>()
                .Lock(Lock.UHoldLock)
                .Where(a => a.site_id == siteId && a.operation_id == operationId && a.kind == kind)
                .Single()
                .ConfigureAwait(false);
            return row != null;
        }

        /// <summary>插入一条内核审计记录</summary>
        public async Task InsertAuditAsync(KernelAuditModel model)
        {
            logger.LogDebug("插入内核审计记录 {OperationId}", model.operation_id);
            await database.From<kernel_audit>()
                .Add(mapper.Map<kernel_audit>(model))
                .ConfigureAwait(false);
        }

        /// <summary>插入一条车辆告警记录</summary>
        public async Task InsertAlarmAsync(VehicleAlarmModel model)
        {
            await database.From<vehicle_alarm>()
                .Add(mapper.Map<vehicle_alarm>(model))
                .ConfigureAwait(false);
        }

        /// <summary>插入一条旧系统日志记录</summary>
        public async Task InsertSysLogAsync(SysLogModel model)
        {
            await database.From<T_SYS_LOG>()
                .Add(mapper.Map<T_SYS_LOG>(model))
                .ConfigureAwait(false);
        }
    }
}
