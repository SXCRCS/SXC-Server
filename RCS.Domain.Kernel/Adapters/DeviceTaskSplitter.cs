using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Adapters;

/// <summary>按"只能走直线"切设备任务的纯函数（无状态，便于单测）</summary>
public static class DeviceTaskSplitter {
    /// <summary>
    /// 车停在第 start 步，在已许可范围 (start, limit] 内切出下一条任务，返回种类与终点步（含）。
    /// 规则：第一个动作是 Wait → 连续 Wait 合成一条 Wait 任务；取 / 放 / 换层 → 单步 PickUp / DropOff / InPlace；
    /// 否则是一条直线：从 start+1 起一直延伸，遇到下一个 Turn90 / Turn180（拐点，车必须在此停稳）、Wait、原地动作、
    /// 折返（同轴反向）或许可末端就截止。例：A→B 直行、B 处 Turn90 到 C → 切成 [A..B]、[B..C..] 两条。
    /// </summary>
    public static (DeviceTaskKind Kind, int ToStep) Next(Route r, int start, int limit) {
        limit = Math.Min(limit, r.LastStep);
        int s = start + 1;
        var first = r.Actions[s] ?? new MoveAction(MoveKind.MoveStraight);
        if (first.Kind == MoveKind.Wait) {
            int e = s;
            while (e + 1 <= limit && r.Actions[e + 1]?.Kind == MoveKind.Wait) e++;
            return (DeviceTaskKind.Wait, e);
        }
        if (first.Kind == MoveKind.PickUp) return (DeviceTaskKind.PickUp, s);
        if (first.Kind == MoveKind.DropOff) return (DeviceTaskKind.DropOff, s);
        if (first.Kind == MoveKind.ChangeLayer) return (DeviceTaskKind.InPlace, s);

        int end = s;
        while (end + 1 <= limit) {
            var nx = r.Actions[end + 1] ?? new MoveAction(MoveKind.MoveStraight);
            if (nx.Kind != MoveKind.MoveStraight) break;          // 拐点 / 等待 / 原地动作：本条直线到此为止
            if (!SameDirection(r, end, end + 1)) break;           // 折返：同轴反向也要停车，另起一条
            end++;
        }
        return (DeviceTaskKind.Straight, end);
    }

    /// <summary>第 b 步的移动是否与第 a 步同轴同向（a ≥ 1）</summary>
    public static bool SameDirection(Route r, int a, int b) =>
        r.Poses[a].Axis == r.Poses[b].Axis
        && Math.Sign(r.Poses[a].CellIdx - r.Poses[a - 1].CellIdx) == Math.Sign(r.Poses[b].CellIdx - r.Poses[b - 1].CellIdx);
}

