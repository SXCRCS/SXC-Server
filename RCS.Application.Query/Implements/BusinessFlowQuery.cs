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
    public Task<BusinessFlowPage> GetRecentAsync(string site, TimeZoneInfo zone, int limit, CancellationToken stop) =>
        limit is < 1 or > 100 ? throw new ArgumentOutOfRangeException(nameof(limit)) :
        ProjectAsync(site, zone, model => model.ReadRecentAsync(site, limit, stop), stop);

    public Task<BusinessFlowPage> GetSelectedAsync(string site, TimeZoneInfo zone, IReadOnlyCollection<int> controlIds,
        CancellationToken stop) =>
        controlIds.Count is < 1 or > 100 ? throw new ArgumentOutOfRangeException(nameof(controlIds)) :
        ProjectAsync(site, zone, model => model.ReadSelectedAsync(site, controlIds, stop), stop);

    private async Task<BusinessFlowPage> ProjectAsync(string site, TimeZoneInfo zone,
        Func<BusinessFlowReadModel, Task<IReadOnlyList<TraceRow>>> read, CancellationToken stop)
    {
        if (Code(site) != site || string.IsNullOrWhiteSpace(site)) throw new ArgumentException("Invalid site.");
        var rows = await read(new BusinessFlowReadModel(wms, database)).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();
        var items = rows.GroupBy(r => r.Id).Select(g => Project(site, zone, g)).ToArray();
        return new(DateTime.UtcNow, items);
    }

    private static string? Code(string? text) => text != null &&
        Regex.IsMatch(text, @"\A[A-Za-z0-9_:.\-]{1,80}\z", RegexOptions.CultureInvariant) ? text : null;

    private static string? Clean(string? text, int max = 120)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static string? Point(string? warehouse, string? code) => Code(code) is not string point ? null :
        Code(warehouse) is string wh ? wh + " / " + point : point;

    private static DateTime? Utc(DateTime? value) =>
        value is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null;

    private static string? Local(DateTime? value) =>
        value?.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static string? LocalShort(DateTime? value) =>
        value?.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static bool IsConveyor(string? taskType) => taskType is
        "ConveyorSend" or "ConveyorReverse" or "ConveyorForward" or "ConveyorReceive";

    private static bool IsElevator(string? taskType) => taskType is
        "ElevatorPickup" or "ElevatorSend" or "ElevatorChangeLayer";

    private static bool IsVehicleSegment(TraceRow row) =>
        row.TaskType == "LanewayVirtual" || row.JobId != null;

    // 作业号 RMS-任务号-主键；2026-12-27 以前的没有主键
    private static bool IsJobOf(string? jobId, long number) => $"{jobId}-".StartsWith($"RMS-{number.ToString(CultureInfo.InvariantCulture)}-", StringComparison.Ordinal);

    // 实时 rms_tasks 仍在时按配置时区复核同代；已归档快照（rms_tasks 已按机制清理）核验 job_id/kind/claim 一致性。
    private static bool ValidJobLink(TraceRow row, TimeZoneInfo zone)
    {
        if (row.JobKind != "Transport" || row.Claim is null or < 0 || row.Number is null or <= 0 ||
            !IsJobOf(row.JobId, row.Number.Value))
            return false;

        if (row.FromSnapshot == 1 || (row.Bindings == 0 && row.DeviceState == "Completed"))
            return true;

        if (row.Created is not DateTime created || !row.OrderUtc.HasValue || row.BoundId != row.JobId)
            return false;

        var local = DateTime.SpecifyKind(created, DateTimeKind.Unspecified);
        return !zone.IsAmbiguousTime(local) && !zone.IsInvalidTime(local) &&
            TimeZoneInfo.ConvertTimeToUtc(local, zone) == Utc(row.OrderUtc);
    }

    private static (string State, string Note) Device(string? value) => value switch
    {
        "Created" => ("Pending", "等待前序完成"),
        "Ready" => ("Waiting", "已就绪，待启动"),
        "Sent" => ("Current", "指令已下发"),
        "Running" => ("Current", "正在运行"),
        "Error" => ("Error", "设备执行异常"),
        "Completed" => ("Done", "已完成"),
        _ => ("Unknown", "设备状态未知")
    };

    private static (string State, string Note) Kernel(string? value) => value switch
    {
        "New" => ("Waiting", "尚未派车"),
        "Claimed" => ("Current", "已认领，等待下发"),
        "Queued" => ("Waiting", "排队等待通行"),
        "Dispatched" => ("Current", "已派发执行"),
        "PickedUp" => ("Current", "已取货，准备送往目标"),
        "InService" => ("Current", "四向车执行中"),
        "ManualRequired" => ("Error", "需人工核实"),
        "Closing" => ("Waiting", "收尾确认中"),
        "Cancelled" => ("Error", "作业已取消"),
        "Completed" => ("Done", "车辆作业已完成"),
        _ => ("Unknown", "作业状态未知")
    };

    private static (string State, string Note) Move(TraceRow row) => (row.MoveState, row.Outcome) switch
    {
        ("Admitted", null) => ("Current", "内核已受理，执行行驶中"),
        ("Rejected", _) => ("Error", "移动请求被拒"),
        ("Ended", "Completed") => ("Done", "移动完成"),
        ("Ended", "Cancelled") => ("Error", "移动取消"),
        ("Ended", "Unreachable") => ("Error", "目标不可达"),
        ("Ended", "Failed" or "Rejected" or "Superseded" or "Dropped") => ("Error", "移动未完成"),
        _ => ("Unknown", "请求结果未知")
    };

    private static string ManagementTitle(string kind) => kind switch
    {
        "Inbound" => "WMS 下发任务",
        "Outbound" => "获取 WMS 任务",
        "Relocation" => "移库任务下发",
        "Transfer" => "越库任务下发",
        "ChangeLayer" => "换层任务下发",
        _ => "管理任务"
    };

    private static string? PatternOf(string kind, bool hasConveyor, bool hasElevator) => kind switch
    {
        "Inbound" => hasElevator
            ? "入库流程：PLC 扫码 → WMS 下发 → 输送/提升机 → 车执行"
            : "入库流程：PLC 扫码 → WMS 下发 → 输送运行 → 车执行",
        "Outbound" => hasElevator
            ? "出库流程：获取 WMS → 车执行 → 提升机/输送动"
            : "出库流程：获取 WMS → 车执行 → 输送动",
        "Relocation" => hasElevator
            ? "移库流程（跨层）：任务下发 → 车执行 ⇄ 提升机"
            : "移库流程：任务下发 → 车执行",
        "Transfer" => hasConveyor
            ? "越库/回退流程：任务下发 → 输送执行"
            : "越库/回退流程：任务下发 → 设备执行",
        "ChangeLayer" => "换层流程：任务下发 → 提升机 / 车执行",
        _ => null
    };

    private static string DeviceReason(string note, string? startDevice, string? endDevice, DateTime? created, DateTime? started)
    {
        var parts = new List<string> { note };
        if (Code(startDevice) is string start && Code(endDevice) is string end)
            parts.Add($"{start} → {end}");
        else if (Code(startDevice) is string onlyStart)
            parts.Add($"设备 {onlyStart}");
        if (started == null && LocalShort(created) is string gen)
            parts.Add($"建段 {gen}");
        return string.Join(" · ", parts);
    }

    private static string? FormatSpan(DateTime? start, DateTime? end)
    {
        if (start is not DateTime s || end is not DateTime e || e < s) return null;
        var sec = (int)Math.Round((e - s).TotalSeconds);
        if (sec < 60) return $"{sec} 秒";
        var min = sec / 60;
        var rem = sec % 60;
        return rem > 0 ? $"{min} 分 {rem} 秒" : $"{min} 分";
    }

    private static BusinessFlow Project(string site, TimeZoneInfo zone, IGrouping<int, TraceRow> order)
    {
        var first = order.First();
        var id = first.Id.ToString(CultureInfo.InvariantCulture);
        var table = first.Archive == 1 ? "IO_CONTROL_HIS" : "IO_CONTROL";
        var kind = first.Kind switch
        {
            1 => "Inbound",
            2 => "Outbound",
            3 => "Relocation",
            4 => "Transfer",
            5 => "ChangeLayer",
            _ => "Other"
        };
        bool duplicateActive = first.Copies > 1 && first.Archive == 0;
        var raw = duplicateActive ? null : first.State;
        var status = raw switch
        {
            0 => "Pending", 7 => "Accepted", 10 => "Executing", 11 => "VehicleExecuting",
            12 => "VehicleCompleted", 900 => "Cancelled", 999 when first.Ended != null => "Completed", _ => "Unknown"
        };
        var wmsAt = duplicateActive ? null : (first.WmsReceivedAt ?? first.Began);
        var began = Local(wmsAt);
        var done = status == "Completed" ? Local(first.Ended) : null;
        var scannedAt = duplicateActive ? null : Local(first.PlcScanAt);
        var scanDevice = duplicateActive ? null : Clean(first.PlcScanDevice, 40);

        var steps = new List<BusinessStep>();
        var tasks = new List<BusinessFlowTask>();
        var events = new List<BusinessEvent>();
        var jobs = new List<TraceRow>();
        bool conflict = first.Copies > 1;
        bool partial = false;

        void Add(string key, string title, string state, string note, string evidence,
            DateTime? beginUtc = null, DateTime? endUtc = null,
            string? beginLocal = null, string? endLocal = null, string? category = null, int? taskId = null) =>
            steps.Add(new(key, title, state, Utc(beginUtc), Utc(endUtc), note, evidence, beginLocal, endLocal, category, taskId));

        // 四向车段的起止设备都是巷道，真正的取放货位在坐标里；快照没存坐标，留空
        void AddTask(TraceRow row, string kind, string state, string? jobId = null, int? vehicle = null) =>
            tasks.Add(new(row.DeviceId!.Value, kind, Code(row.TaskType), state,
                Code(kind == BusinessFlowTask.Shuttle ? row.StartCell : row.StartDevice),
                Code(kind == BusinessFlowTask.Shuttle ? row.EndCell : row.EndDevice),
                jobId, vehicle is > 0 ? vehicle : null, Clean(row.DeviceError, 240), Local(row.StartTime), Local(row.EndTime)));

        // 1. 入库专属前置节点：PLC 扫码 / 申请条码时间
        if (!duplicateActive && kind == "Inbound")
        {
            if (first.PlcScanAt is DateTime scanTime)
            {
                var waitWms = FormatSpan(scanTime, wmsAt);
                var scanParts = new List<string>();
                if (scanDevice != null) scanParts.Add($"扫码站台 {scanDevice}");
                scanParts.Add("PLC 触发条码申请");
                if (waitWms != null) scanParts.Add($"WMS 响应耗时 {waitWms}");
                Add("scan", "PLC 扫码申请", "Done", string.Join(" · ", scanParts),
                    "business_flow_trace · PLC 扫码触发",
                    beginLocal: scannedAt, endLocal: scannedAt, category: "Scan");
            }
            else
            {
                Add("scan", "PLC 扫码申请", status == "Pending" ? "Pending" : "Unknown",
                    "未采集到扫码时间（历史单据或非扫码入口建单）",
                    "business_flow_trace · 暂无 PLC 扫码记录",
                    category: "Scan");
            }
        }

        // 2. WMS 下发 / 接收任务节点（按任务类型区分文案）
        var info = status switch
        {
            "Pending" => "待接收", "Accepted" => "已接收", "Executing" => "执行中",
            "VehicleExecuting" => "车辆执行中", "VehicleCompleted" => "车辆环节已完成，等待整单完结",
            "Cancelled" => "已取消", "Completed" => "已完成",
            _ when duplicateActive => "实时主单重复，不能确定当前状态",
            _ when raw == 999 => "缺有效结束时间", _ => "主单状态未知"
        };
        Add("management", ManagementTitle(duplicateActive ? "Other" : kind),
            status == "Pending" ? "Waiting" : status == "Unknown" ? "Unknown" : "Done",
            $"#{id} · {info}" + (first.Copies > 1 && !duplicateActive ? " · 多条归档，已按主单去重" : ""),
            $"{table}.CONTROL_ID · CONTROL_STATUS={raw?.ToString() ?? "未知"}",
            beginLocal: began, category: "Wms");

        // 3. 设备与车辆分段（严格按 TASK_ORDER 真实顺序展开，按 TASK_TYPE 准确区分输送 / 提升机 / 四向车）
        var devices = order.Where(x => x.DeviceId != null).GroupBy(x => x.DeviceId).ToArray();
        bool hasConveyor = devices.Any(g => IsConveyor(g.First().TaskType));
        bool hasElevator = devices.Any(g => IsElevator(g.First().TaskType));
        int conveyorCount = devices.Count(g => IsConveyor(g.First().TaskType));
        int elevatorCount = devices.Count(g => IsElevator(g.First().TaskType));
        int vehicleCount = devices.Count(g => IsVehicleSegment(g.First()));

        if (devices.Length == 0)
        {
            Add("device:missing", "设备分段", "Unknown",
                first.Archive == 1 ? "历史归档单未留存设备分段快照" :
                conflict ? "主单冲突，停止关联" :
                status == "Pending" ? "任务尚未拆解设备路径" : "未保留设备分段记录（旧单已清理）",
                "缺 T_DEVICE_TASK / business_flow_segment 关联", category: "Device");
            Add("kernel:missing", "派车与执行", "Unknown", "缺少可追溯的内核关联", "未按车号或时间推算", category: "Vehicle");
        }

        int conveyorIndex = 0;
        int elevatorIndex = 0;
        int vehicleIndex = 0;
        int otherIndex = 0;

        foreach (var group in devices.Take(BusinessFlowReadModel.DeviceLimit))
        {
            var d = group.First();
            var (state, note) = Device(d.DeviceState);
            var srcTable = d.FromSnapshot == 1 ? "business_flow_segment" : "T_DEVICE_TASK";
            var devEvidence = $"{srcTable} · {d.TaskType ?? "Device"} · 段 {d.DeviceId} · 序 {d.Ord}";

            // 3a. 输送线分段：独立展示“输送运行”及精确开始/结束时间，不生成虚假“派车与执行”
            if (IsConveyor(d.TaskType))
            {
                AddTask(d, BusinessFlowTask.Device, state);
                var title = conveyorCount > 1 ? $"输送运行 {++conveyorIndex}" : "输送运行";
                if (state == "Unknown") partial = true;
                Add("device:" + d.DeviceId, title, state,
                    DeviceReason(note, d.StartDevice, d.EndDevice, d.TaskTime, d.StartTime),
                    devEvidence,
                    beginLocal: Local(d.StartTime), endLocal: Local(d.EndTime), category: "Conveyor", taskId: d.DeviceId);
                continue;
            }

            // 3b. 提升机分段：独立展示提升机取/送/换层及起止时间
            if (IsElevator(d.TaskType))
            {
                AddTask(d, BusinessFlowTask.Device, state);
                var baseTitle = d.TaskType switch
                {
                    "ElevatorPickup" => "提升机取货",
                    "ElevatorSend" => "提升机送货",
                    "ElevatorChangeLayer" => "提升机换层",
                    _ => "提升机运行"
                };
                var title = elevatorCount > 1 ? $"{baseTitle} {++elevatorIndex}" : baseTitle;
                if (state == "Unknown") partial = true;
                Add("device:" + d.DeviceId, title, state,
                    DeviceReason(note, d.StartDevice, d.EndDevice, d.TaskTime, d.StartTime),
                    devEvidence,
                    beginLocal: Local(d.StartTime), endLocal: Local(d.EndTime), category: "Elevator", taskId: d.DeviceId);
                continue;
            }

            // 3c. 四向车分段（LanewayVirtual）：绑定 kernel_job + move_request 展开派车 / 前往取货 / 运至目标
            if (IsVehicleSegment(d))
            {
                var key = "kernel:" + d.DeviceId;
                var segTag = vehicleCount > 1 ? $" {++vehicleIndex}" : "";
                string ends = Code(d.StartCell ?? d.StartDevice) is string start && Code(d.EndCell ?? d.EndDevice) is string end
                    ? $" · {start} → {end}" : "";

                if (d.Bindings > 1 || (d.Number > 0 && d.SameNumber != 1) ||
                    (d.JobId != null && !ValidJobLink(d, zone)))
                {
                    conflict = true;
                    AddTask(d, BusinessFlowTask.Shuttle, "Unknown");
                    Add(key, "四向车执行" + segTag, "Unknown", "绑定重复或作业代次无法核实，不合并", "关联冲突",
                        beginLocal: Local(d.StartTime), endLocal: Local(d.EndTime), category: "Vehicle", taskId: d.DeviceId);
                    continue;
                }

                if (d.JobId == null)
                {
                    if (d.DeviceState is "Created" or "Ready")
                    {
                        var waitNote = d.DeviceState == "Created"
                            ? "等待前序输送/提升机完成后派车"
                            : "已就绪，等待内核派车";
                        AddTask(d, BusinessFlowTask.Shuttle, state);
                        Add(key, "四向车执行" + segTag, d.DeviceState == "Created" ? "Pending" : "Waiting",
                            waitNote + ends, devEvidence,
                            beginLocal: Local(d.StartTime), endLocal: Local(d.EndTime), category: "Vehicle", taskId: d.DeviceId);
                    }
                    else
                    {
                        partial = true;
                        AddTask(d, BusinessFlowTask.Shuttle, state);
                        Add("device:" + d.DeviceId, "四向车执行" + segTag, state,
                            DeviceReason(note, d.StartDevice, d.EndDevice, d.TaskTime, d.StartTime),
                            devEvidence,
                            beginLocal: Local(d.StartTime), endLocal: Local(d.EndTime), category: "Vehicle", taskId: d.DeviceId);
                    }
                    continue;
                }

                jobs.Add(d);
                var (jobState, jobNote) = Kernel(d.JobState);
                if (jobState == "Unknown") partial = true;
                AddTask(d, BusinessFlowTask.Shuttle, jobState, d.JobId, d.ClaimedBy);
                Add(key, "四向车派车" + segTag, jobState,
                    jobNote + (d.ClaimedBy is > 0 ? $" · {d.ClaimedBy} 号车" : "") + ends,
                    $"{d.JobId} · 认领 v{d.Claim}",
                    beginUtc: d.CreatedUtc, category: "Vehicle", taskId: d.DeviceId);
                if (d.CreatedUtc is DateTime registered)
                    events.Add(new(Utc(registered)!.Value, "Created", $"{d.JobId} · 四向车作业登记"));

                var moves = group.Where(m => m.RequestId != null).ToArray();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                if (moves.Length == 0)
                {
                    partial = true;
                    Add(key + ":missing", "四向车行驶" + segTag, d.JobState is "New" or "Claimed" ? "Waiting" : "Unknown",
                        "该认领版本暂无移动请求记录", "缺 move_request", category: "Vehicle", taskId: d.DeviceId);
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
                    Add(key + ":" + m.Segment, (m.Segment == 1 ? "前往取货" : "运至目标") + segTag, moveState,
                        $"{m.Vehicle} 号车 · {moveNote}", "move_request · " + m.RequestId,
                        beginUtc: m.SubmittedUtc,
                        endUtc: m.MoveState is "Ended" or "Rejected" ? m.MoveUtc : null,
                        category: "Vehicle", taskId: d.DeviceId);
                    if (m.SubmittedUtc is DateTime submitted)
                        events.Add(new(Utc(submitted)!.Value, "MoveSubmitted", $"{m.Vehicle} 号车 · {(m.Segment == 1 ? "前往取货" : "运至目标")} ({m.RequestId})"));
                }
                if (moves.Length > BusinessFlowReadModel.MoveLimit || ids.Count < moves.Length)
                {
                    partial = true;
                    Add(key + ":gap", "执行记录不完整", "Unknown", "部分请求超限或校验不一致", "未拼接不可信记录", category: "Vehicle", taskId: d.DeviceId);
                }
                continue;
            }

            // 3d. 其他自定义设备段
            AddTask(d, BusinessFlowTask.Device, state);
            if (state == "Unknown") partial = true;
            Add("device:" + d.DeviceId, $"设备段 {++otherIndex}", state,
                DeviceReason(note, d.StartDevice, d.EndDevice, d.TaskTime, d.StartTime),
                devEvidence,
                beginLocal: Local(d.StartTime), endLocal: Local(d.EndTime), category: "Device", taskId: d.DeviceId);
        }

        if (devices.Length > BusinessFlowReadModel.DeviceLimit)
        {
            partial = true;
            Add("device:more", "其余设备段", "Unknown", $"仅展示前 {BusinessFlowReadModel.DeviceLimit} 段", "已截断", category: "Device");
        }

        // 4. 业务完成回执节点
        var receipt = status switch
        {
            "Completed" => ("Done", "业务单已完成 · " + done!.Replace('T', ' ')),
            "Cancelled" => ("Error", "管理任务已取消，不计完成量"),
            "Unknown" => ("Unknown", info),
            "VehicleCompleted" => ("Waiting", "车辆环节已完成，等待后段设备或主单完结"),
            _ => ("Pending", "等待全部环节完成后回执")
        };
        Add("receipt", "业务完成", receipt.Item1, receipt.Item2, table + " · CONTROL_STATUS + CONTROL_END_TIME",
            endLocal: done, category: "Receipt");

        // 唯一四向车作业时公开顶层车号与路线进度（允许同单包含输送/提升机分段）。
        var sole = !conflict && jobs.Count == 1 ? jobs[0] : null;
        var current = sole?.CurrentRequest != null ?
            order.FirstOrDefault(m => m.RequestId == sole.CurrentRequest && m.MoveState == "Admitted" &&
                m.Vehicle == sole.ClaimedBy && m.Vehicle > 0) : null;
        var routeId = current?.LastStep is >= 0 ? Code(current.RouteId) : null;
        var last = routeId != null ? current?.LastStep : null;
        var confirmed = current?.Confirmed >= 0 && current.Confirmed <= last ? current.Confirmed : null;
        var granted = current?.Granted >= 0 && current.Granted <= last &&
                      (!confirmed.HasValue || current.Granted >= confirmed) ? current.Granted : null;
        var link = conflict ? "Ambiguous" : devices.Length == 0 ? "Missing" : partial ? "Partial" : "Verified";
        var effectiveKind = duplicateActive ? "Other" : kind;
        var pattern = PatternOf(effectiveKind, hasConveyor, hasElevator);

        return new(id, raw, table, link, done, effectiveKind, status,
            duplicateActive ? null : Point(first.Wh1, first.Point1), duplicateActive ? null : Point(first.Wh2, first.Point2),
            sole?.JobId, sole?.Claim?.ToString(CultureInfo.InvariantCulture), sole?.ClaimedBy is > 0 ? sole.ClaimedBy : null,
            current?.RequestId, routeId, confirmed, granted, last, Utc(sole?.UpdatedUtc), steps, tasks,
            events.OrderBy(e => e.AtUtc).ToArray(),
            duplicateActive ? null : Clean(first.Barcode, 80),
            duplicateActive ? null : Clean(first.ManageId, 100),
            duplicateActive ? null : Clean(first.MaterialName, 120),
            began,
            duplicateActive ? null : Clean(first.ErrorText, 240),
            scannedAt,
            scanDevice,
            pattern);
    }
}
