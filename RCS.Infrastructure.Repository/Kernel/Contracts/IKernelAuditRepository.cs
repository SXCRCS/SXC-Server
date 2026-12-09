#nullable enable
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain;
using Kean.Domain.Shared;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
namespace Kean.Infrastructure.Repository.Kernel;

/// <summary>内核审计、告警与旧系统日志持久化仓储接口（对应 kernel_audit / vehicle_alarm / T_SYS_LOG）</summary>
public interface IKernelAuditRepository
{
    Task<long> GetFencingTokenAsync(string siteId);
    Task<bool> AuditExistsForUpdateAsync(string siteId, Guid operationId, string kind);
    Task InsertAuditAsync(kernel_audit model);
    Task InsertAlarmAsync(vehicle_alarm model);
    Task InsertSysLogAsync(T_SYS_LOG model);
}
