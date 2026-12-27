using AutoMapper;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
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
        public void SetCommandTimeout(int seconds) => database.CommandTimeout = seconds;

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

        /// <summary>把 beforeUtc 之前的内核审计迁入历史表</summary>
        public async Task<int> ArchiveAuditAsync(string siteId, DateTime beforeUtc, int batch)
        {
            var rows = (await database.From<kernel_audit>()
                .Where(a => a.site_id == siteId && a.at_utc < beforeUtc)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).ToList();
            if (rows.Count == 0) return 0;

            var ids = rows.Select(a => a.audit_id).ToList();
            await database.From<kernel_audit_his>().AddRange(mapper.Map<List<kernel_audit_his>>(rows)).ConfigureAwait(false);
            await database.From<kernel_audit>().Where(a => ids.Contains(a.audit_id)).Delete().ConfigureAwait(false);
            return rows.Count;
        }

        /// <summary>插入一条车辆告警记录</summary>
        public async Task InsertAlarmAsync(VehicleAlarmModel model)
        {
            // 一台车同时只执行一个业务任务：状态 1~4 = 已派给它还没完成
            if (model.rms_id is int rms && (await database.From<rms_tasks>()
                    .Where(t => t.Rms_Id == rms && t.status > 0 && t.status < 600)
                    .Select().ConfigureAwait(false)).FirstOrDefault() is { } task)
            {
                model.task_no = task.Task_no;
                model.barcode = task.pallet_barcode;
            }
            await database.From<vehicle_alarm>()
                .Add(mapper.Map<vehicle_alarm>(model))
                .ConfigureAwait(false);
        }

        /// <summary>给还没复位的告警写复位时间（升级前的告警已批量确认，不补时间）</summary>
        public async Task ClearAlarmsAsync(string siteId, int? rmsId, string kind, DateTime utc)
        {
            var schema = database.From<vehicle_alarm>()
                .Where(a => a.site_id == siteId && a.cleared_at_utc == null && a.at_utc <= utc && (a.ack_by == null || a.ack_by != "Version_011"));
            schema = rmsId.HasValue ? schema.Where(a => a.rms_id == rmsId.Value) : schema.Where(a => a.rms_id == null);
            if (kind != null)
            {
                schema = schema.Where(a => a.kind == kind);
            }
            foreach (var alarm in (await schema.Select().ConfigureAwait(false)).ToList())
            {
                await database.From<vehicle_alarm>()
                    .Where(a => a.alarm_id == alarm.alarm_id)
                    .Update(new { cleared_at_utc = utc, updated_at_utc = utc, version = alarm.version + 1 })
                    .ConfigureAwait(false);
            }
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
