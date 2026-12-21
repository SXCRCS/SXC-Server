using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;

namespace Kean.Domain.Kernel.TaskFlow;

internal static class ManualProjection
{
    public static TaskFlowItem[] Project(ManualSnapshot frame, CellCodeIndex codes)
    {
        var site = frame.Site;
        // 复用交通图对当前阻挡、前方占用和过期等待边的既有判定，不从任意相邻车辆推测。
        var blocks = site.Vehicles.Select(v => v.LastConfirmed.Layer).Where(l => l > 0).Distinct()
            .SelectMany(l => KernelFloorTraffic.FromSnapshot(site,codes,l).Blocks).ToDictionary(b => b.RmsId);
        var audit = (site.Audit ?? []).OfType<RouteStateChanged>().ToLookup(a => a.RequestId);
        return frame.Rows.Select(row =>
        {
            var m = row.Move;
            var live = m.State == MoveRequestState.Admitted;
            var car = live ? site.Vehicles.FirstOrDefault(v => v.RmsId == m.RmsId && v.RequestId == m.RequestId) : null;
            var route = car?.RouteId is string routeId ? site.Routes.FirstOrDefault(r =>
                r.RmsId == m.RmsId && r.Route.RouteId == routeId && r.Route.Job?.RequestId == m.RequestId) : null;
            var block = car != null ? blocks.GetValueOrDefault(m.RmsId) : null;
            var goal = codes.CodeOf(m.GoalCell);
            var status = m.State switch {
                MoveRequestState.Ended => m.Outcome?.ToString() ?? "Dropped",
                MoveRequestState.Rejected => "Rejected",
                _ when car?.ManualRequired == true => "ManualRequired",
                _ when car is { Closing:true } or { CancelPending:true } || m.CancelRequested => "Closing",
                _ when car != null && (!car.Online || car.Freeze != null || car.DispatchUnknown ||
                    car.State is VehicleState.Fault or VehicleState.Maintenance or VehicleState.Locating ||
                    site.RunState != SiteRunState.Running || block?.Kind is "Waiting" or "TargetOccupied") => "Blocked",
                _ when route != null => "Executing",
                _ when car?.PendingGoal != null || car?.ContinuationGoal != null => "Queued",
                _ => "Planning"
            };
            var events = audit[m.RequestId].Where(a => a.RmsId == m.RmsId).OrderBy(a => a.Seq).ToArray();
            var log = new List<FlowEvent>{new(m.SubmittedUtc,"Submitted",$"指定车 {m.RmsId} · 目标 {goal ?? "未知"}")};
            foreach (var a in events)
                log.Add(new(a.Utc, a.To.ToString(),$"路线 {a.RouteId} · {a.Purpose} · {a.To} ({a.Cause})"));
            if (!live) log.Add(new(m.UpdatedUtc,status,m.Reason ?? m.Detail ?? status));
            var entered = events.FirstOrDefault(e => e.To == RouteStatus.Planned)?.Utc;
            var issued = events.FirstOrDefault(e => e.To is RouteStatus.Dispatched or RouteStatus.Executing)?.Utc;
            bool routed = route != null || events.Length > 0;
            var atGoal = status == "Completed";
            var stepReason = status switch {
                "ManualRequired" => "内核已暂停自动处理，需人工核实原请求" + (row.WaitReason == null ? "" : $" · {row.WaitReason}"),
                "Closing" => "自动取消终止，等待停稳证据，不提前释放占用",
                "Blocked" when car?.Online == false => "车辆离线，等待恢复报位",
                "Blocked" when car?.Freeze != null || car?.DispatchUnknown == true => "指令或存储状态未确认，许可冻结",
                "Blocked" when block != null => $"阻挡：{block.Reason} · {block.CellCode}",
                "Blocked" => $"车辆状态 {car?.State} · 场地 {site.RunState}",
                "Queued" => row.WaitReason == null ? "等待内核自动续程" : $"排队重试 · {row.WaitReason}",
                "Executing" when route?.Route.Purpose == RoutePurpose.TemporaryEvasion => "临时退让，完成临时路线不代表原目标到达",
                "Executing" when car?.AwaitingFinalConfirm == true => "收到完成信号，等待末步确认",
                "Executing" => $"确认 {car?.ConfirmedStep} · 许可 {car?.GrantedStep} · 末步 {route?.Route.LastStep}",
                "Planning" => "已登记，等待确认规划结果",
                _ => m.Reason ?? m.Detail ?? status
            };
            string attention = status switch {
                "Queued" or "Blocked" or "Closing" => "Waiting",
                "ManualRequired" => "Error", _ => "Current"
            };
            var steps = new List<FlowStep> {
                new("submit","指定车辆","Done",m.SubmittedUtc,m.SubmittedUtc,$"车 {m.RmsId}","会话请求账本 · SubmittedUtc"),
                new("plan","路径规划",routed ? "Done" : live ? attention : atGoal ? "Unknown" : "Error",
                    m.SubmittedUtc,entered,!routed ? stepReason : null,entered != null ? "RouteStateChanged.Planned" : routed ? "路线记录" : "请求账本"),
                new("execute","路线执行",atGoal ? routed ? "Done" : "Unknown" : routed && live ? attention :
                    routed ? "Error" : "Pending",issued,null,routed ? stepReason : null,route != null ? "内核路线水位" : "路线迁移事件"),
            };
            if (car?.ManualRequired == true)
                steps.Add(new("intervention","人工核实","Waiting",null,null,row.Recovery.Reason,"ManualRequired"));
            steps.Add(new("end","原终点确认",live ? "Pending" : atGoal ? "Done" : "Error",null,
                live ? null : m.UpdatedUtc,live ? null : stepReason,"请求账本 · Outcome"));
            return new TaskFlowItem(m.RequestId,"Live","ManualMove",null,status,m.RmsId,
                route?.Route is { Purpose: RoutePurpose.BusinessMove, LastStep: >= 0 } active && car?.ReplanCount == 0 &&
                    events.All(e => e.RouteId == active.RouteId) ? codes.CodeOf(active.Poses[0].CellIdx) : null,
                goal,car == null ? null : codes.CodeOf(car.LastConfirmed.CellIdx),route?.Route.RouteId ?? m.RouteId,
                route == null ? null : car?.ConfirmedStep,route == null ? null : car?.GrantedStep,route?.Route.LastStep,
                log.Max(e => e.AtUtc).CompareTo(m.UpdatedUtc) > 0 ? log.Max(e => e.AtUtc) : m.UpdatedUtc,
                steps.ToArray(),block,Estimate(frame, m, status, car, route, block, goal),log.OrderBy(e => e.AtUtc).ToArray(),
                row.Recovery,m.RequestId,null);
        }).ToArray();
    }

    // 与内核 PlannedArrival() 同口径，绝不用距离比例或“剩余步数 × 常量”伪造 ETA。
    private static GoalEstimate Estimate(ManualSnapshot frame, MoveRequestRecord m, string status, VehicleView? v,
        RouteView? route, KernelFloorBlock? block, string? goal)
    {
        GoalEstimate None(string reason) => new(null,reason,goal);
        if (m.State != MoveRequestState.Admitted) return None("原请求已结束");
        if (status != "Executing" || v == null || block != null || v.HoldBlocker != null ||
            v.State != VehicleState.Working || v.AwaitingFinalConfirm || v.PendingCause != null)
            return None("未执行、受阻或待确认，暂不估时");
        if (goal == null || route is not { Status: RouteStatus.Executing or RouteStatus.Dispatched } ||
            route.Route is not { Purpose: RoutePurpose.BusinessMove, Success:true, LastStep: > 0 } r ||
            r.Poses[^1].CellIdx != m.GoalCell || v.ContinuationGoal != null)
            return None("没有直达原终点的有效路线");
        if (v.ConfirmedStep < 0 || v.ConfirmedStep >= r.LastStep || v.GrantedStep <= v.ConfirmedStep ||
            v.GrantedStep > r.LastStep || r.Poses[v.ConfirmedStep].CellIdx != v.LastConfirmed.CellIdx ||
            r.Reservations.Count < r.LastStep || !double.IsFinite(frame.TickMs) || frame.TickMs <= 0 ||
            v.DelayTicks < 0 || r.Reservations.Take(r.LastStep).Where((x,i) => x.CellIdx != r.Poses[i].CellIdx ||
                x.Layer != r.Poses[i].Layer || x.FromTick > x.ToTick ||
                (i > 0 && x.ToTick < r.Reservations[i-1].ToTick)).Any())
            return None("水位、报位或预约时间窗不足");
        var remaining = (long)VehicleRuntime.PlannedArrival(r,r.LastStep) + v.DelayTicks - frame.Site.NowTick;
        var seconds = Math.Ceiling(remaining * frame.TickMs / 1000d);
        if (seconds <= 0 || seconds > int.MaxValue) return None("计划时间已过或不可信，待新一轮确认");
        return new((int)seconds,"按本路线预约到达拍与顺延量估算，仅到原目标，不含后续交接",goal);
    }
}
