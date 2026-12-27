using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel;
using Kean.Domain.Shared;
using Kean.Domain;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Threading;
using System;
using static Kean.Domain.Kernel.Services.KernelPersistenceConverter;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 内核审计与告警持久化服务（IKernelAuditSink）：
    /// 将审计事件写入 kernel_audit，告警写入 vehicle_alarm 并按 WriteSysLog 同步写 T_SYS_LOG。
    /// </summary>
    public sealed class PersistentKernelAuditSink(IBackgroundWorkUnit<IKernelAuditRepository> uow, KernelOptions options) : IKernelAuditSink
    {
        private readonly string _site = options.SiteId;

        /// <summary>告警是否同时写 T_SYS_LOG（默认写，全部级别）</summary>
        public bool WriteSysLog { get; set; } = true;

        /// <summary>全局格 → 格码（会话组装时给）</summary>
        public Func<int, string?>? CodeOf { get; set; }

        /// <summary>和内核别的写库同一个上限：许可推送排在同一条通道里，这里卡住会拖住它</summary>
        private Task WriteAsync(Func<IKernelAuditRepository, Task> work, bool replayable = false) => uow.Execute(repo =>
        {
            repo.SetCommandTimeout((int)Math.Ceiling(Math.Max(0, options.StoreTimeoutMs) / 1000.0));
            return work(repo);
        }, replayable);

        public Task ClearAlarmsAsync(int? rmsId, AlarmKind? kind, DateTime utc) =>
            WriteAsync(repo => repo.ClearAlarmsAsync(_site, rmsId, kind?.ToString(), utc));

        public Task WriteAuditAsync(KernelAuditEvent e) => WriteAsync(repo => repo.InsertAuditAsync(new KernelAuditModel
        {
            audit_id = Guid.NewGuid(),
            site_id = _site,
            operation_id = Guid.NewGuid(),
            user_op_id = null,
            actor = "kernel",
            kind = Trunc(e.GetType().Name, 32),
            before_json = "{}",
            after_json = JsonSerializer.Serialize(e, e.GetType()),
            at_utc = e.Utc,
        }), replayable: true);   // 可能与定时归档撞上死锁，自动重放

        public Task WriteAlarmAsync(Alarm a) => WriteAsync(async repo =>
        {
            string msg = a.Message.Length > 500 ? a.Message[..500] : a.Message;
            await repo.InsertAlarmAsync(new VehicleAlarmModel
            {
                alarm_id = Guid.NewGuid(),
                site_id = _site,
                rms_id = a.RmsId,
                level = a.Level.ToString(),
                kind = Trunc(a.Kind.ToString(), 32),
                message = msg,
                code = Trunc(a.Code ?? KernelAlarmCodes.Of(a.Kind), 64),
                params_json = a.Args is { Count: > 0 } args ? JsonSerializer.Serialize(args) : null,
                layer = a.Layer,
                cell_idx = a.CellIdx,
                route_id = a.RouteId == null ? null : Trunc(a.RouteId, 64),
                cell_code = a.CellIdx is int cell ? CodeOf?.Invoke(cell) : null,
                axis = a.Axis?.ToString(),
                at_utc = a.UtcAt,
                cleared_at_utc = CanClear(a) ? null : a.UtcAt,
                version = 1,
                updated_at_utc = a.UtcAt,
            }).ConfigureAwait(false);

            if (!WriteSysLog) return;
            var localNow = DateTime.Now;
            await repo.InsertSysLogAsync(new SysLogModel
            {
                LOG_TIME = a.UtcAt.ToLocalTime(),
                LOG_MSG = Trunc($"内核{a.Level}:{a.Kind}", 50),
                LOG_USER = null,
                LOG_IP = null,
                LOG_REQ = Trunc($"kernel/alarm/{_site}/{a.RmsId?.ToString() ?? "-"}", 100),
                LOG_DATA = a.Message,
                CREATE_TIME = localNow,
                UPDATE_TIME = localNow,
            }).ConfigureAwait(false);
        });

        /// <summary>以后会不会有复位：车的警告、严重告警在车恢复正常时复位，场地的只有占用冲突会（见 KernelJournal）；其余是一次性的事，写的时候就算已复位，不然永远显示没复位</summary>
        private static bool CanClear(Alarm a) => a.Level is AlarmLevel.Warning or AlarmLevel.Critical && (a.RmsId is not null || a.Kind == AlarmKind.InvariantViolated);

        private static string Trunc(string s, int n) => s.Length > n ? s[..n] : s;
    }
}
