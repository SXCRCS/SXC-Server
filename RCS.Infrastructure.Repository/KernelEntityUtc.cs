#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Kean.Infrastructure.Database.Repository.Default.Entities;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 读库后的 UTC 标记（数据库读回的 DateTime 为 Unspecified）。2026-12-09 合并"行模型 → 实体"两层映射时，
    /// 取代原 AutoMapper 反向映射里的 Utc(...)；字段清单由对拍工具（outputs/ddd-evaluation/MappingDiffScenario.cs.txt）从原映射实测得出，
    /// 见 outputs/ddd-evaluation/mapping-table.tsv（read_marks_utc = Y）。null 集合按原 AutoMapper 默认行为返回空列表。
    /// </summary>
    internal static class KernelEntityUtc
    {
        private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
        private static DateTime? Utc(DateTime? d) => d is DateTime x ? Utc(x) : null;

        internal static T_SYS_LOG? AsUtc(this T_SYS_LOG? e)
        {
            if (e == null) return null;
            return e;
        }

        internal static List<T_SYS_LOG> AsUtc(this IEnumerable<T_SYS_LOG>? xs) => xs == null ? new List<T_SYS_LOG>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static device_task? AsUtc(this device_task? e)
        {
            if (e == null) return null;
            e.created_at_utc = Utc(e.created_at_utc);
            e.started_at_utc = Utc(e.started_at_utc);
            e.finished_at_utc = Utc(e.finished_at_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<device_task> AsUtc(this IEnumerable<device_task>? xs) => xs == null ? new List<device_task>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static kernel_audit? AsUtc(this kernel_audit? e)
        {
            if (e == null) return null;
            e.at_utc = Utc(e.at_utc);
            return e;
        }

        internal static List<kernel_audit> AsUtc(this IEnumerable<kernel_audit>? xs) => xs == null ? new List<kernel_audit>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static kernel_job? AsUtc(this kernel_job? e)
        {
            if (e == null) return null;
            e.created_at_utc = Utc(e.created_at_utc);
            e.deadline_utc = Utc(e.deadline_utc);
            e.lost_since_utc = Utc(e.lost_since_utc);
            e.order_time_utc = Utc(e.order_time_utc);
            e.queued_since_utc = Utc(e.queued_since_utc);
            e.status_since_utc = Utc(e.status_since_utc);
            e.unknown_since_utc = Utc(e.unknown_since_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<kernel_job> AsUtc(this IEnumerable<kernel_job>? xs) => xs == null ? new List<kernel_job>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static kernel_operation? AsUtc(this kernel_operation? e)
        {
            if (e == null) return null;
            e.at_utc = Utc(e.at_utc);
            return e;
        }

        internal static List<kernel_operation> AsUtc(this IEnumerable<kernel_operation>? xs) => xs == null ? new List<kernel_operation>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static lease? AsUtc(this lease? e)
        {
            if (e == null) return null;
            e.acquired_at_utc = Utc(e.acquired_at_utc);
            e.released_at_utc = Utc(e.released_at_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<lease> AsUtc(this IEnumerable<lease>? xs) => xs == null ? new List<lease>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static outbox_msg? AsUtc(this outbox_msg? e)
        {
            if (e == null) return null;
            e.created_at_utc = Utc(e.created_at_utc);
            e.next_retry_utc = Utc(e.next_retry_utc);
            e.published_at_utc = Utc(e.published_at_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<outbox_msg> AsUtc(this IEnumerable<outbox_msg>? xs) => xs == null ? new List<outbox_msg>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static route? AsUtc(this route? e)
        {
            if (e == null) return null;
            e.created_at_utc = Utc(e.created_at_utc);
            e.first_submitted_at_utc = Utc(e.first_submitted_at_utc);
            e.order_time_utc = Utc(e.order_time_utc);
            return e;
        }

        internal static List<route> AsUtc(this IEnumerable<route>? xs) => xs == null ? new List<route>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static route_step? AsUtc(this route_step? e)
        {
            if (e == null) return null;
            return e;
        }

        internal static List<route_step> AsUtc(this IEnumerable<route_step>? xs) => xs == null ? new List<route_step>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static site_runtime? AsUtc(this site_runtime? e)
        {
            if (e == null) return null;
            e.updated_at_utc = Utc(e.updated_at_utc);
            e.writer_heartbeat_utc = Utc(e.writer_heartbeat_utc);
            return e;
        }

        internal static List<site_runtime> AsUtc(this IEnumerable<site_runtime>? xs) => xs == null ? new List<site_runtime>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static tick_epoch? AsUtc(this tick_epoch? e)
        {
            if (e == null) return null;
            e.ended_at_utc = Utc(e.ended_at_utc);
            e.startup_utc = Utc(e.startup_utc);
            return e;
        }

        internal static List<tick_epoch> AsUtc(this IEnumerable<tick_epoch>? xs) => xs == null ? new List<tick_epoch>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static vehicle_alarm? AsUtc(this vehicle_alarm? e)
        {
            if (e == null) return null;
            e.ack_at_utc = Utc(e.ack_at_utc);
            e.at_utc = Utc(e.at_utc);
            e.cleared_at_utc = Utc(e.cleared_at_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<vehicle_alarm> AsUtc(this IEnumerable<vehicle_alarm>? xs) => xs == null ? new List<vehicle_alarm>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static vehicle_intent? AsUtc(this vehicle_intent? e)
        {
            if (e == null) return null;
            e.accepted_at_utc = Utc(e.accepted_at_utc);
            e.eligible_since_utc = Utc(e.eligible_since_utc);
            e.order_time_utc = Utc(e.order_time_utc);
            e.queue_deadline_utc = Utc(e.queue_deadline_utc);
            e.submitted_at_utc = Utc(e.submitted_at_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<vehicle_intent> AsUtc(this IEnumerable<vehicle_intent>? xs) => xs == null ? new List<vehicle_intent>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static vehicle_occupancy? AsUtc(this vehicle_occupancy? e)
        {
            if (e == null) return null;
            e.projected_at_utc = Utc(e.projected_at_utc);
            return e;
        }

        internal static List<vehicle_occupancy> AsUtc(this IEnumerable<vehicle_occupancy>? xs) => xs == null ? new List<vehicle_occupancy>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static vehicle_runtime? AsUtc(this vehicle_runtime? e)
        {
            if (e == null) return null;
            e.last_confirmed_at_utc = Utc(e.last_confirmed_at_utc);
            e.last_device_utc = Utc(e.last_device_utc);
            e.online_since_utc = Utc(e.online_since_utc);
            e.order_time_utc = Utc(e.order_time_utc);
            e.req_recovery_since_utc = Utc(e.req_recovery_since_utc);
            e.route_state_since_utc = Utc(e.route_state_since_utc);
            e.state_since_utc = Utc(e.state_since_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<vehicle_runtime> AsUtc(this IEnumerable<vehicle_runtime>? xs) => xs == null ? new List<vehicle_runtime>() : xs.Select(x => x.AsUtc()!).ToList();

        internal static wcs_user_op? AsUtc(this wcs_user_op? e)
        {
            if (e == null) return null;
            e.requested_at_utc = Utc(e.requested_at_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<wcs_user_op> AsUtc(this IEnumerable<wcs_user_op>? xs) => xs == null ? new List<wcs_user_op>() : xs.Select(x => x.AsUtc()!).ToList();
    }
}
