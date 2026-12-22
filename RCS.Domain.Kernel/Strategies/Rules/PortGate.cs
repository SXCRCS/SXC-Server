using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;

namespace Kean.Domain.Kernel.Strategies.Rules;

/// <summary>站台口的放行规则（纯函数）：一个口同时只放一台车进去放货，站台能放才放行。Cell = 站台那一格，返回 null = 可以</summary>
public static class PortGate
{
    /// <summary>任务起终点里，不是货位的就是站台</summary>
    public static bool IsPort(SiteMap map, int cell) => map.Cells[cell].Type is not (CellType.Cell or CellType.Charger);

    /// <summary>已取货的车现在能不能进口放货。car = 正在口里、或已放行还没放完的别的车</summary>
    public static TaskWait? Drop(int cell, StationState station, int? car) =>
        car is int rms ? new TaskWait(TaskWait.PortCar, cell, RmsId: rms) : station switch
        {
            StationState.Ready => null,
            StationState.Goods => new TaskWait(TaskWait.PortGoods, cell),
            StationState.Logic => new TaskWait(TaskWait.PortLogic, cell),
            StationState.Unreadable => new TaskWait(TaskWait.PortError, cell),
            _ => new TaskWait(TaskWait.PortBusy, cell),
        };

    /// <summary>现在能不能派车去站台取货。car = 已派去这个站台取货、还没取走的车（站台上的货是它的）</summary>
    public static TaskWait? Pick(int cell, StationState station, int? car) =>
        car is int rms ? new TaskWait(TaskWait.PortCar, cell, RmsId: rms) : station switch
        {
            StationState.Ready => null,
            StationState.Empty => new TaskWait(TaskWait.PortEmpty, cell),
            StationState.Unreadable => new TaskWait(TaskWait.PortError, cell),
            _ => new TaskWait(TaskWait.PortBusy, cell),
        };
}
