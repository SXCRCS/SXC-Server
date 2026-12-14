#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Wms;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

public sealed class BusinessFlowQuery(IWmsDb wms, IDefaultDb database) : IBusinessFlowQuery
{
    public async Task<BusinessFlowPage> GetAsync(string site, TimeZoneInfo zone, int limit, CancellationToken stop)
    {
        if (limit is < 1 or > 100 || Code(site) != site || string.IsNullOrWhiteSpace(site))
            throw new ArgumentException("Invalid site or window.");
        var rows = await new BusinessFlowReadModel(wms, database).ReadAsync(site, limit, stop).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        var items = rows.GroupBy(r => r.Id).Select(g => Project(site, zone, g)).ToArray();
        return new(DateTime.UtcNow, items);
    }

    private static string? Code(string? text) => text != null &&
        Regex.IsMatch(text, @"\A[A-Za-z0-9_:.\-]{1,80}\z", RegexOptions.CultureInvariant) ? text : null;

    private static string? Point(string? warehouse, string? code) => Code(code) is not string point ? null :
        Code(warehouse) is string wh ? wh + " / " + point : point;

    private static DateTime? Utc(DateTime? value) =>
        value is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;

    // BusinessBridge.NewJob 将 create_time 转为 UTC；这里按配置的业务时区复核。只作已绑定
    // job_id 的同代否决条件，绝不按时间找候选；换时区、DST 歧义或丢精度均宁可断链。
    private static bool SameGeneration(TraceRow row, TimeZoneInfo zone)
    {
        if (row.Created is not DateTime created || !row.OrderUtc.HasValue || row.JobKind != "Transport" ||
            row.Claim is null or < 0 || row.Number is null or <= 0 || row.BoundId != row.JobId ||
            row.JobId != "RMS-" + row.Number.Value.ToString(CultureInfo.InvariantCulture)) return false;
        var local = DateTime.SpecifyKind(created, DateTimeKind.Unspecified);
        return !zone.IsAmbiguousTime(local) && !zone.IsInvalidTime(local) &&
            TimeZoneInfo.ConvertTimeToUtc(local, zone) == Utc(row.OrderUtc);
    }

    private static (string State, string Note) Device(string? value) => value switch
    {
        "Created" => ("Pending", "已建立"), "Ready" or "ReadyAm" => ("Waiting", "就绪"),
        "Sent" => ("Current", "已下发"), "Running" => ("Current", "执行中"),
        "Error" => ("Error", "设备段异常"), "Completed" => ("Done", "已完成"),
        _ => ("Unknown", "设备段状态未知")
    };

    private static (string State, string Note) Kernel(string? value) => value switch
    {
        "New" => ("Waiting", "尚未派车"), "Claimed" => ("Current", "已认领，等待下发"),
        "Queued" => ("Waiting", "排队中"), "Dispatched" => ("Current", "已下发"),
        "PickedUp" => ("Current", "内核取货阶段，非实物凭证"), "InService" => ("Current", "服务中"),
        "ManualRequired" => ("Error", "需人工核实"), "Closing" => ("Waiting", "收尾中"),
        "Cancelled" => ("Error", "作业取消"), "Completed" => ("Done", "作业已完成"),
        _ => ("Unknown", "作业状态未知")
    };

    private static (string State, string Note) Move(TraceRow row) => (row.MoveState, row.Outcome) switch
    {
        ("Admitted", null) => ("Current", "内核已受理，未必已行驶"),
        ("Rejected", _) => ("Error", "请求被拒"),
        ("Ended", "Completed") => ("Done", "移动完成"),
        ("Ended", "Cancelled") => ("Error", "移动取消"),
        ("Ended", "Unreachable") => ("Error", "目标不可达"),
        ("Ended", "Failed" or "Rejected" or "Superseded" or "Dropped") => ("Error", "移动未完成"),
        _ => ("Unknown", "请求结果未知")
    };

    private static BusinessFlow Project(string site, TimeZoneInfo zone, IGrouping<int, TraceRow> order)
    {
        var first = order.First();
        var id = first.Id.ToString(CultureInfo.InvariantCulture);
        var table = first.Archive == 1 ? "IO_CONTROL_HIS" : "IO_CONTROL";
        var kind = first.Kind switch { 1 => "Inbound", 2 => "Outbound", 3 => "Relocation", _ => "Other" };
        bool duplicateActive = first.Copies > 1 && first.Archive == 0;
        var raw = duplicateActive ? null : first.State;
        var status = raw switch
        {
            0 => "Pending", 7 => "Accepted", 10 => "Executing", 11 => "VehicleExecuting",
            12 => "VehicleCompleted", 900 => "Cancelled", 999 when first.Ended != null => "Completed", _ => "Unknown"
        };
        var done = status == "Completed" ? first.Ended?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) : null;
        var steps = new List<BusinessStep>();
        var events = new List<BusinessEvent>();
        var jobs = new List<TraceRow>();
        bool conflict = first.Copies > 1;
        bool partial = false;
        void Add(string key, string title, string state, string note, string evidence,
            DateTime? begin = null, DateTime? end = null) =>
            steps.Add(new(key, title, state, Utc(begin), Utc(end), note, evidence));
        var info = status switch
        {
            "Pending" => "待接收", "Accepted" => "已接收", "Executing" => "执行中",
            "VehicleExecuting" => "车辆执行中", "VehicleCompleted" => "车辆环节已完成，不代表整单完成",
            "Cancelled" => "已取消", "Completed" => "已登记完成，未倒推各段执行时间",
            _ when duplicateActive => "实时主单重复，不能确定当前状态",
            _ when raw == 999 => "缺有效结束时间", _ => "主单状态未知"
        };
        Add("management", "管理任务", status == "Pending" ? "Waiting" : status == "Unknown" ? "Unknown" : "Done",
            $"#{id} · {info}" + (first.Copies > 1 && !duplicateActive ? " · 多条归档，已按主单去重" : ""),
            $"{table}.CONTROL_ID · CONTROL_STATUS={raw?.ToString() ?? "未知"}");
        var devices = order.Where(x => x.DeviceId != null).GroupBy(x => x.DeviceId).ToArray();
        if (devices.Length == 0)
        {
            Add("device:missing", "设备分段", "Unknown",
                first.Archive == 1 ? "归档缺少可核验的设备关联，不回连当前设备段" :
                conflict ? "主单冲突，停止关联" : "没有保留相关设备段，不等于没有执行", "缺 TASK_GROUP 关联");
            Add("kernel:missing", "派车与执行", "Unknown", "缺少可追溯的内核关联", "未按车号或时间推算");
        }
        int displayIndex = 0;
        foreach (var group in devices.Take(BusinessFlowReadModel.DeviceLimit))
        {
            var d = group.First();
            var key = "kernel:" + d.DeviceId;
            var (state, note) = Device(d.DeviceState);
            string ends = Code(d.StartDevice) is string start && Code(d.EndDevice) is string end
                ? $" · {start} → {end}" : "";
            Add("device:" + d.DeviceId, $"设备段 {++displayIndex}", state, note + ends,
                $"T_DEVICE_TASK · 组 {id} · 段 {d.DeviceId} · 原序 {d.Ord}");
            if (state == "Unknown") partial = true;
            if (d.Bindings > 1 || (d.Number > 0 && d.SameNumber != 1) ||
                (d.JobId != null && !SameGeneration(d, zone)))
            {
                conflict = true;
                Add(key, "派车与执行", "Unknown", "绑定重复或作业代次无法核实，不合并", "关联冲突");
                continue;
            }
            if (d.JobId == null)
            {
                partial = true;
                Add(key, "派车与执行", "Unknown", d.BoundId == null
                    ? "没有明确绑定的车辆作业，可能为非车辆段或关联已清理" : "本站无对应作业记录",
                    "缺 rms_tasks.job_id 或同站 kernel_job");
                continue;
            }
            jobs.Add(d);
            var (jobState, jobNote) = Kernel(d.JobState);
            if (jobState == "Unknown") partial = true;
            Add(key, "内核派车", jobState, jobNote + (d.ClaimedBy is > 0 ? $" · 车 {d.ClaimedBy}" : ""),
                $"{d.JobId} · 认领 v{d.Claim}", d.CreatedUtc);
            if (d.CreatedUtc is DateTime registered)
                events.Add(new(Utc(registered)!.Value, "Created", $"{d.JobId} · 内核作业登记"));

            var moves = group.Where(m => m.RequestId != null).ToArray();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (moves.Length == 0)
            {
                partial = true;
                Add(key + ":missing", "内核执行", d.JobState is "New" or "Claimed" ? "Waiting" : "Unknown",
                    "该认领版本暂无移动请求记录", "缺 move_request");
            }
            foreach (var m in moves.Take(BusinessFlowReadModel.MoveLimit))
            {
                if (m.Segment is not (1 or 2) || m.RequestId != $"{site}:{m.JobId}:S{m.Segment}:C{m.Claim}" ||
                    !ids.Add(m.RequestId) || m.Vehicle is null or <= 0 ||
                    (m.ClaimedBy.HasValue && m.Vehicle != m.ClaimedBy))
                {
                    conflict = true;
                    continue;
                }
                var (moveState, moveNote) = Move(m);
                if (moveState == "Unknown") partial = true;
                Add(key + ":" + m.Segment, m.Segment == 1 ? "前往取货" : "运至目标", moveState,
                    $"车 {m.Vehicle} · {moveNote}", "move_request · " + m.RequestId,
                    m.SubmittedUtc, m.MoveState is "Ended" or "Rejected" ? m.MoveUtc : null);
                if (m.SubmittedUtc is DateTime submitted)
                    events.Add(new(Utc(submitted)!.Value, "MoveSubmitted", $"车 {m.Vehicle} · {m.RequestId}"));
            }
            if (moves.Length > BusinessFlowReadModel.MoveLimit || ids.Count < moves.Length)
            {
                partial = true;
                Add(key + ":gap", "执行记录不完整", "Unknown", "部分请求超限或校验不一致", "未拼接不可信记录");
            }
        }
        if (devices.Length > BusinessFlowReadModel.DeviceLimit)
        {
            partial = true;
            Add("device:more", "其余设备段", "Unknown", $"仅展示前 {BusinessFlowReadModel.DeviceLimit} 段", "已截断");
        }
        var receipt = status switch
        {
            "Completed" => ("Done", "主单完成 · 站点时间 " + done!.Replace('T', ' ')),
            "Cancelled" => ("Error", "管理任务已取消，不计完成量"),
            "Unknown" => ("Unknown", info),
            "VehicleCompleted" => ("Waiting", "车辆环节完成，等待主单完成回写"),
            _ => ("Pending", "尚无最终完成记录")
        };
        Add("receipt", "业务回执", receipt.Item1, receipt.Item2, table + " · CONTROL_STATUS + CONTROL_END_TIME");

        // 只在唯一作业、唯一当前请求、同版同路线时公开顶层进度；不能将末段冒充全程水位。
        var sole = !conflict && jobs.Count == 1 && devices.Length == 1 ? jobs[0] : null;
        var current = sole?.CurrentRequest != null ?
            order.FirstOrDefault(m => m.RequestId == sole.CurrentRequest && m.MoveState == "Admitted" &&
                m.Vehicle == sole.ClaimedBy && m.Vehicle > 0) : null;
        var routeId = current?.LastStep is >= 0 ? Code(current.RouteId) : null;
        var last = routeId != null ? current?.LastStep : null;
        var confirmed = current?.Confirmed >= 0 && current.Confirmed <= last ? current.Confirmed : null;
        var granted = current?.Granted >= 0 && current.Granted <= last &&
                      (!confirmed.HasValue || current.Granted >= confirmed) ? current.Granted : null;
        var link = conflict ? "Ambiguous" : devices.Length == 0 ? "Missing" : partial ? "Partial" : "Verified";
        return new(id, raw, table, link, done, duplicateActive ? "Other" : kind, status,
            duplicateActive ? null : Point(first.Wh1, first.Point1), duplicateActive ? null : Point(first.Wh2, first.Point2),
            sole?.JobId, sole?.Claim?.ToString(CultureInfo.InvariantCulture), sole?.ClaimedBy is > 0 ? sole.ClaimedBy : null,
            current?.RequestId, routeId, confirmed, granted, last, Utc(sole?.UpdatedUtc), steps,
            events.OrderBy(e => e.AtUtc).ToArray());
    }
}
