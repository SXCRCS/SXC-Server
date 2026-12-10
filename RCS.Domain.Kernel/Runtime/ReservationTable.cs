using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/ReservationTable.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


/// <summary>
/// yzc: 一条软预约：某车某 Route 第 Step 步在某层某格的原计划窗口 [From, To)（方案 §7.3）。
/// yzc: 编排层 #8/#9（W2）：每条活跃窗口带所属作业定序键的同版副本（Key + KeyVersion），判据② 同窗比先后时直接读窗口里的键，
/// yzc: 不回查车辆；水位 / 状态 / 路线身份仍要回查（见 SiteRuntime.YieldBlocker）。原窗口不随 Delay 改写，只按 RouteId 删除
/// </summary>
internal sealed record CellReservation(int RmsId, string RouteId, int Step, int Layer, int CellIdx, int FromTick, int ToTick,
                                       OrderKey Key, long KeyVersion);

/// <summary>
/// yzc: 预约表（方案 §7.3、§10.3.1）——软预约的唯一存放处：内存、不落库、只按 RouteId 归属增删。
/// yzc: 编排层 #28：按 (层, 格) 索引（多层同格号不串）；编排层 #4：这里只存原窗口、不判冲突——提交前的冲突复查由 SiteRuntime
/// yzc: 用"当前完整投影"（PlanningView：软预约 + 执行占用含车尾 + 收尾 / 冻结永久占用 + 残余 + 隔离）做，与规划同一口径，
/// yzc: 通过后才 Commit 整条路线（全成或全败）。判据② 用原窗口比先后，三者共用半开区间运算 Tick.Overlaps，但不共用"重叠即拒绝"函数
/// </summary>
internal sealed class ReservationTable {
    private readonly Dictionary<(int Layer, int Cell), List<CellReservation>> _byCell = new();
    // yzc: 按 RouteId 索引，删除时按归属精确删（绝不按窗口值匹配，两条 Route 可能有完全相同的窗口）
    private readonly Dictionary<string, List<CellReservation>> _byRoute = new();

    /// <summary>yzc: 该 Route 是否还有软预约。重启后软预约为空（不落库），规划视图据此把这类 Route 的占用按永久障碍投影（§7.3、§8.9）</summary>
    public bool HasRoute(string routeId) => _byRoute.TryGetValue(routeId, out var l) && l.Count > 0;

    public IReadOnlyList<CellReservation> At(int layer, int cellIdx) =>
        _byCell.TryGetValue((layer, cellIdx), out var l) ? l : (IReadOnlyList<CellReservation>)Array.Empty<CellReservation>();

    /// <summary>
    /// yzc: 写入一条 Route 的全部窗口（调用方已用当前完整投影复查通过）。窗口带路线作业上下文的定序键副本；
    /// yzc: 路线没有作业上下文属于编程错误（内核提交的每条路线都带），直接抛异常，不退化为车号序
    /// </summary>
    public void Commit(int rmsId, Route route) {
        var job = route.Job ?? throw new InvalidOperationException($"路线 {route.RouteId} 缺少作业上下文，不能写入预约表");
        var list = new List<CellReservation>(route.Reservations.Count);
        for (int s = 0; s < route.Reservations.Count; s++) {
            var w = route.Reservations[s];
            var r = new CellReservation(rmsId, route.RouteId, s, w.Layer, w.CellIdx, w.FromTick, w.ToTick, job.Key, job.Version);
            list.Add(r);
            var key = (w.Layer, w.CellIdx);
            if (!_byCell.TryGetValue(key, out var cl)) _byCell[key] = cl = new List<CellReservation>();
            cl.Add(r);
        }
        _byRoute[route.RouteId] = list;
    }

    /// <summary>yzc: 删除整条 Route 的窗口（完成 / 失败 / 取消 / 残余占用走完）</summary>
    public void RemoveRoute(string routeId) => RemoveWhere(routeId, _ => true);

    /// <summary>yzc: 覆盖式重发时，旧 Route 在已许可步之后的窗口作废（不会再执行），已许可部分保留作残余占用</summary>
    public void RemoveStepsAfter(string routeId, int lastKeptStep) => RemoveWhere(routeId, r => r.Step > lastKeptStep);

    private void RemoveWhere(string routeId, Func<CellReservation, bool> pred) {
        if (!_byRoute.TryGetValue(routeId, out var list)) return;
        foreach (var r in list.Where(pred).ToList()) {
            if (_byCell.TryGetValue((r.Layer, r.CellIdx), out var cl)) cl.Remove(r);
            list.Remove(r);
        }
        if (list.Count == 0) _byRoute.Remove(routeId);
    }

    /// <summary>yzc: 【章节13-编排层】某层全部软预约（规划视图构造不可变快照时一次投影用，只在循环线程调用）</summary>
    /// <summary>shk：全部层的软预约（多层地图格号全局唯一，规划视图一次投影全部层）【迁移方案§2.3.10】</summary>
    public IEnumerable<CellReservation> All() {
        foreach (var kv in _byCell)
            foreach (var r in kv.Value) yield return r;
    }

    public IEnumerable<CellReservation> OnLayer(int layer) {
        foreach (var kv in _byCell)
            if (kv.Key.Layer == layer)
                foreach (var r in kv.Value) yield return r;
    }

    public void Clear() { _byCell.Clear(); _byRoute.Clear(); }
}
