#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Kean.Infrastructure.Database.Repository.Default.Entities;

namespace Kean.Infrastructure.Repository
{
    /// <summary>数据库读回的时间不带时区标记，内核表里存的都是 UTC，读出来后补上标记</summary>
    internal static class KernelEntityUtc
    {
        private static DateTime Utc(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc);
        private static DateTime? Utc(DateTime? d) => d is DateTime x ? Utc(x) : null;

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

        internal static lease? AsUtc(this lease? e)
        {
            if (e == null) return null;
            e.acquired_at_utc = Utc(e.acquired_at_utc);
            e.released_at_utc = Utc(e.released_at_utc);
            e.updated_at_utc = Utc(e.updated_at_utc);
            return e;
        }

        internal static List<lease> AsUtc(this IEnumerable<lease>? xs) => xs == null ? new List<lease>() : xs.Select(x => x.AsUtc()!).ToList();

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

    }
}
