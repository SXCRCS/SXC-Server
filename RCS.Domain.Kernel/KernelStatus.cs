using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Kean.Domain.Kernel.Legacy;
namespace Kean.Domain.Kernel
{
    /// <summary>内核状态里的一台车（格码、状态、在线、载货、路线、是否待人工）</summary>
    public sealed record KernelVehicleStatus(int RmsId, string State, bool Online, string? Cell, int Layer, bool Loaded, string? RouteId, string? RequestId, bool ManualRequired, string? StateDetail, KernelVehicleWait? Wait = null);

    /// <summary>写在车上的提示（没有能去的充电位、停在桩上没充电、路上被哪台车挡住）：代码、充电位格码、挡路的车、在等的提升机和它的故障码，文字由前端按语言翻译，见 TaskWait</summary>
    public sealed record KernelVehicleWait(string Code, string? Cell, int? RmsId = null, string? Lift = null, int? Fault = null);

    /// <summary>内核状态里的一个活动作业</summary>
    public sealed record KernelJobStatus(string JobId, string Kind, string Status, int? ClaimedBy, int Segment, int Priority);

    /// <summary>
    /// 内核状态（KernelController 的状态查询）：模式、是否在运行、场地运行状态、链路是否在监听（遗留：端口没绑上一眼可见）、地图版本、
    /// 车辆、活动作业、派车是否暂停、孤儿车、最近告警、投影最近错误、
    /// 配置了但从没上报过位置的车（内核不知道它停在哪，别的车会从它停的格开过去；登记过又断线的不算，它的格一直占着）
    /// </summary>
    public sealed record KernelStatus(
        string Mode,
        bool Running,
        string? RunState,
        bool LinkListening,
        long BuildId,
        IReadOnlyList<KernelVehicleStatus> Vehicles,
        IReadOnlyList<KernelJobStatus> Jobs,
        bool DispatchPaused,
        IReadOnlyList<int> Orphans,
        IReadOnlyList<string> RecentAlarms,
        string? ProjectionError,
        IReadOnlyList<int> Unreported)
    {
        /// <summary>从当前会话取一份状态（未运行返回只有模式的空状态）</summary>
        public static async Task<KernelStatus> OfAsync(KernelHost host)
        {
            var s = host.Session;
            if (s == null) return new KernelStatus(KernelMode.Off.ToString(), false, null, false, 0, [], [], false, [], [], null, []);
            var snap = await s.Runtime.QueryAsync().ConfigureAwait(false);
            var waits = s.Coordinator?.CarWaitsSnapshot();
            KernelVehicleWait? WaitOf(int rms) => waits?.GetValueOrDefault(rms) is { } w ? new KernelVehicleWait(w.Code, w.Cell is int c ? s.Publication.Codes.CodeOf(c) : null, w.RmsId, w.Lift, w.Fault) : null;
            var vehicles = snap.Vehicles.OrderBy(v => v.RmsId).Select(v => new KernelVehicleStatus(v.RmsId, v.State.ToString(), v.Online,
                s.Publication.Codes.CodeOf(v.LastConfirmed.CellIdx), v.LastConfirmed.Layer, v.Load == LoadState.Loaded, v.RouteId, v.RequestId, v.ManualRequired, v.StateDetail, WaitOf(v.RmsId))).ToList();
            var jobs = s.Jobs?.All().Where(j => JobRules.IsActive(j.Status) || j.Status == JobStatus.New)
                .OrderBy(j => j.JobId, StringComparer.Ordinal)
                .Select(j => new KernelJobStatus(j.JobId, j.Kind.ToString(), j.Status.ToString(), j.ClaimedBy, j.Segment, j.Priority)).ToList() ?? new List<KernelJobStatus>();
            var alarms = (s.Coordinator?.AlarmsSnapshot() ?? Array.Empty<string>()).TakeLast(20)
                .Concat(snap.Alarms.TakeLast(20).Select(a => a.ToString() ?? "")).ToList();
            return new KernelStatus(s.Mode.ToString(), true, snap.RunState.ToString(), s.Link.IsListening?.Invoke() ?? true, s.Publication.BuildId,
                vehicles, jobs, s.Coordinator?.DispatchPaused ?? false, s.Coordinator?.OrphanVehicles.OrderBy(x => x).ToList() ?? new List<int>(),
                alarms, s.Projection?.LastError, s.Link.DeviceNos.Keys.Except(snap.Vehicles.Select(v => v.RmsId)).OrderBy(x => x).ToList());
        }
    }
}
