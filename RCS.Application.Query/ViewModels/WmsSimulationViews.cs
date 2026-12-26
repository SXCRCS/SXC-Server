#nullable enable
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Kean.Application.Query.ViewModels;

public enum WmsOrderType { Inbound = 1, Outbound = 2, Move = 3 }

/// <summary>选巷道的方式：Lane = 做满一条再换，Spread = 各巷道轮流，Random = 随机</summary>
public enum WmsPickStrategy { Lane, Spread, Random }

/// <param name="Manual">真 = 只在 <paramref name="Starts"/>、<paramref name="Ends"/> 里选，不看数量、列和选巷道的方式</param>
/// <param name="Count">自动选时要几单</param>
/// <param name="Bay">只选这一列；移库只限制起点</param>
/// <param name="Stations">入库的起点或出库的终点，多个时轮流用，同一条巷道的货可以来自不同站台</param>
public sealed record WmsPlanRequest(int Layer, [EnumDataType(typeof(WmsOrderType))] WmsOrderType Type, bool Manual = false,
    [Range(1, 50)] int Count = 1, WmsPickStrategy Strategy = WmsPickStrategy.Lane, int? Bay = null,
    string[]? Stations = null, string[]? Starts = null, string[]? Ends = null);

/// <param name="Starts">选中的取货货位，按下单顺序；移库时可能比 <paramref name="Ends"/> 多</param>
/// <param name="Ends">选中的放货货位，按下单顺序</param>
/// <param name="Skipped">手动指定、但不符合规则的货位</param>
/// <param name="Conflict">有货位因为巷道里有不能同时做的单而没选</param>
public sealed record WmsPlanView(IReadOnlyList<WmsPlanTask> Tasks, IReadOnlyList<string> Starts, IReadOnlyList<string> Ends, IReadOnlyList<string> Skipped, bool Conflict);

public sealed record WmsPlanTask(string Start, string End);

/// <param name="Inbound">能入到这一层的站台</param>
/// <param name="Outbound">这一层能出到的站台</param>
public sealed record WmsSimulationLayerView(int Layer, IReadOnlyList<int> Layers, IReadOnlyList<WmsStationView> Inbound,
    IReadOnlyList<WmsStationView> Outbound, IReadOnlyList<WmsSlotView> Slots);

/// <param name="Direct">四向车直接取放货的层间线口；否则是输送线的出入口</param>
public sealed record WmsStationView(string Code, bool Direct);

/// <param name="Busy">有没做完的任务</param>
public sealed record WmsSlotView(string Code, int Bay, bool Loaded, bool Busy);
