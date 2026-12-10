using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace Kean.Domain.Kernel.Repositories
{
    /// <summary>内核审计、告警与旧系统日志持久化仓储接口（对应 kernel_audit / vehicle_alarm / T_SYS_LOG）</summary>
    public interface IKernelAuditRepository
    {
        Task<long> GetFencingTokenAsync(string siteId);
        Task<bool> AuditExistsForUpdateAsync(string siteId, Guid operationId, string kind);
        Task InsertAuditAsync(KernelAuditModel model);
        Task InsertAlarmAsync(VehicleAlarmModel model);
        Task InsertSysLogAsync(SysLogModel model);
    }
}
