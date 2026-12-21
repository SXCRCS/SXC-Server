namespace Kean.Domain.Kernel.TaskFlow;

/// <summary>只以有依据的状态、认领版本、请求及事件作为证据；不将作业完成时间补到未知节点。</summary>
public static class HistoryProjection
{
    public static TaskFlowItem Project(JobHistory j)
    {
        var facts = j.Events.Where(f => f.Claim == j.Claim).OrderBy(f => f.Seq).ToArray();
        var claimants = facts.Where(e => e.Vehicle != null).Select(e => e.Vehicle)
            .Concat(j.Moves.Select(m => (int?)m.Vehicle)).Append(j.Vehicle).Where(i => i != null).Distinct().ToArray();
        var terminal = j.Status is "Completed" or "Cancelled";
        // 未结束的作业只认当前认领的车：已与车解绑的（待人工）不能再从移动记录推回原来的车；已结束的才按留痕推断
        int? vehicle = !terminal ? j.Vehicle : claimants.Length == 1 ? claimants[0] : null;
        var timeline = new List<FlowEvent>{ new(j.CreatedUtc, "Created", "作业已登记") };
        foreach (var e in j.Events.OrderBy(e => e.Seq))
        {
            var text = e.Type switch {
                "JobClaimed" => "已认领", "JobDispatched" => "已派车", "JobPickedUp" => "已取货",
                "JobReleased" => "已释放认领", "JobCompleted" => "作业完成", "JobCancelled" => "作业已取消",
                "JobManualRequired" => "等待人工", "JobQueued" => "已排队", _ => e.Type
            };
            timeline.Add(new(e.Utc, e.Type, $"认领 v{e.Claim} · {text}" + (e.Vehicle is int car ? $" · 车 {car}" : "")));
        }
        var steps = new List<FlowStep> { new("created","作业登记","Done",j.CreatedUtc,j.CreatedUtc,null,"kernel_job.created_at_utc") };
        var exception = j.Status is "ManualRequired" or "Closing" or "Cancelled";
        bool waiting = j.Status == "New";
        FlowStep Node(string id, string label, string kind, bool current = false)
        {
            var ev = facts.LastOrDefault(e => e.Type == kind);
            var actual = j.Status == kind[3..];
            var time = ev?.Utc ?? (actual ? j.StatusUtc : null);
            var known = ev != null || actual;
            return new(id, label, known ? "Done" : current ? "Waiting" : terminal ? "Unknown" : "Pending",
                time, time, current && !known ? (kind == "JobDispatched" ? "已认领，等待下发" : "未派车，等待调度器认领") : !known && terminal ? "没有该阶段的独立证据" : null,
                ev != null ? $"outbox_msg · {ev.Type} · #{ev.Seq}" : actual ? "kernel_job.status" : "无匹配事件");
        }
        steps.Add(Node("claim","派车认领","JobClaimed",waiting));
        steps.Add(Node("dispatch","任务下发","JobDispatched",j.Status == "Claimed"));
        void Moves(int part)
        {
            foreach (var m in j.Moves.Where(m => m.Segment == part).OrderBy(m => m.SubmittedUtc).ThenBy(m => m.RequestId, StringComparer.Ordinal))
            {
                bool ended = m.State is "Ended" or "Rejected";
                var result = m.Outcome ?? m.State;
                var name = j.Kind == "Transport" ? (part == 1 ? "前往取货" : "运至终点") : "前往目标";
                steps.Add(new($"move:{m.RequestId}",name,result == "Completed" ? "Done" : ended ? "Error" : "Unknown",
                    m.SubmittedUtc,ended ? m.UpdatedUtc : null,$"车 {m.Vehicle} · {result}",$"move_request · {m.RequestId}"));
                timeline.Add(new(m.SubmittedUtc, "MoveSubmitted", $"车 {m.Vehicle} · {name} · {m.RequestId}"));
                if (ended) timeline.Add(new(m.UpdatedUtc, "MoveEnded", $"{name} · {result}"));
            }
        }
        Moves(1);
        if (j.Kind == "Transport") steps.Add(Node("pickup","取货确认","JobPickedUp"));
        foreach (int part in j.Moves.Select(m => m.Segment).Where(s => s != 1).Distinct().Order()) Moves(part);
        if (j.Status == "Completed") steps.Add(Node("end","作业完成","JobCompleted"));
        else
        {
            var message = j.Status switch {
                "Cancelled" => "已取消", "ManualRequired" => "等待人工介入", "Closing" => "自动取消终止，等待停稳证据",
                "New" => "尚未派车", "Queued" => "排队中", "Claimed" => "已认领，等待下发", "Dispatched" => "已下发",
                "PickedUp" => "已取货", "InService" => "充电中", _ => j.Status
            };
            steps.Add(new("state",message,exception ? "Error" : "Waiting",j.StatusUtc,
                terminal ? j.StatusUtc : null,"只读记录，不代表当前内核仍在执行","kernel_job.status"));
            if (j.StatusUtc is DateTime at) timeline.Add(new(at, j.Status, message));
        }

        // 当前请求有明确编号时，只能显示相同编号的路线；无编号且末段时间并列时不猜。
        var latest = j.RequestId != null ? j.Moves.SingleOrDefault(m => m.RequestId == j.RequestId) :
            j.Moves.GroupBy(m => m.SubmittedUtc).OrderByDescending(g => g.Key).FirstOrDefault() is { } group &&
            group.Count() == 1 ? group.Single() : null;
        return new($"JOB:{j.Id}","History",j.Kind,j.Id,j.Status,vehicle,j.Source,j.Destination,null,latest?.RouteId,
            null,null,null,j.UpdatedUtc,steps.ToArray(),null,new(null,"历史作业无实时路线，不预测到达时间",j.Destination),
            timeline.OrderBy(e => e.AtUtc).ToArray(),RecoveryOption.Deny("历史作业仅供查看，不支持恢复或重发"),
            j.RequestId ?? latest?.RequestId, j.Claim.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
}
