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
        /// <summary>这个工作单元里之后每条 SQL 最多跑多少秒</summary>
        void SetCommandTimeout(int seconds);
        Task<long> GetFencingTokenAsync(string siteId);
        Task<bool> AuditExistsForUpdateAsync(string siteId, Guid operationId, string kind);
        Task InsertAuditAsync(KernelAuditModel model);
        /// <summary>把 beforeUtc 之前的内核审计迁入历史表，返回迁移条数</summary>
        Task<int> ArchiveAuditAsync(string siteId, DateTime beforeUtc, int batch);
        /// <summary>插入告警；车辆告警同时记下该车正在执行的任务号与条码</summary>
        Task InsertAlarmAsync(VehicleAlarmModel model);
        /// <summary>给还没复位的告警写复位时间（rmsId 为空 = 场地告警，kind 为空 = 不限种类）</summary>
        Task ClearAlarmsAsync(string siteId, int? rmsId, string? kind, DateTime utc);
        Task InsertSysLogAsync(SysLogModel model);
    }
}
