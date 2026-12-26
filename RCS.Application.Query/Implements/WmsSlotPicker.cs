#nullable enable
using Kean.Application.Query.ViewModels;
using Kean.Domain.Kernel.Simulation;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Kean.Application.Query.Implements;

/// <summary>一单对某条巷道来说是哪一种：入库、出库，移库分成移进（终点在这里）和移出（起点在这里）</summary>
[Flags]
public enum WmsLaneWork { None = 0, In = 1, Out = 2, MoveIn = 4, MoveOut = 8 }

/// <summary>还没做完的单。起点、终点不是货位时为空，两头都是货位的就是移库</summary>
/// <param name="Taken">货已从起点取走：起点那一格不再占用，但整单做完之前仍算巷道里有这一单</param>
public sealed record WmsOpenOrder(int? From, int? To, bool Taken);

/// <summary>
/// 按 WMS 的规则一格一格选货位，选过的当作已经下单：
/// 放货后，巷道里的空位都还要到得了，不留空洞。取货只取到得了的；外侧的货没有任务时挡着里侧，所以先取外侧。
/// 同一条巷道里不能同时有的只有三对：出库和入库、出库和移进、入库和移出。
/// 依赖快照已把单端尽头巷道归一化为 Cells[0] 在开口一侧。
/// </summary>
public sealed class WmsSlotPicker
{
    private readonly List<LaneState> _lanes;
    private LaneState? _last;

    /// <param name="snapshot">内核只读快照（巷道开口方向已归一化）</param>
    /// <param name="layer">楼层</param>
    /// <param name="orders">还没做完的单</param>
    public WmsSlotPicker(WmsSimulationKernelSnapshot snapshot, int layer, IReadOnlyCollection<WmsOpenOrder> orders)
    {
        var incoming = orders.Select(o => o.To).OfType<int>().ToHashSet();
        var leaving = orders.Where(o => !o.Taken).Select(o => o.From).OfType<int>().ToHashSet();
        var work = orders.Where(o => o.From is not null).Select(o => (Cell: o.From!.Value, Work: o.To is null ? WmsLaneWork.Out : WmsLaneWork.MoveOut))
            .Concat(orders.Where(o => o.To is not null).Select(o => (Cell: o.To!.Value, Work: o.From is null ? WmsLaneWork.In : WmsLaneWork.MoveIn)))
            .ToLookup(x => x.Cell, x => x.Work);
        _lanes = [.. snapshot.Lanes.Where(l => l.Layer == layer).Select(lane =>
        {
            var full = ImmutableArray.CreateBuilder<bool>(lane.Cells.Count);
            var usable = ImmutableArray.CreateBuilder<bool>(lane.Cells.Count);
            var free = new bool[lane.Cells.Count];
            for (int i = 0; i < lane.Cells.Count; i++)
            {
                int c = lane.Cells[i];
                snapshot.Cells.TryGetValue(c, out var cell);
                bool hasGoods = snapshot.Goods.Contains(c);
                bool isUsable = cell is { IsSlot: true, Blocked: false };
                bool isFull = cell is null || cell.Blocked || cell.LoadedNoEntry
                    || incoming.Contains(c)
                    || (hasGoods && !leaving.Contains(c));
                full.Add(isFull);
                usable.Add(isUsable);
                free[i] = isUsable && hasGoods && !leaving.Contains(c) && !incoming.Contains(c);
            }
            return new LaneState(
                new LaneStock(lane.Cells, lane.Through, full.MoveToImmutable(), usable.MoveToImmutable()),
                free,
                lane.Cells.SelectMany(c => work[c]).Aggregate(WmsLaneWork.None, (all, w) => all | w));
        })];
    }

    /// <summary>有货位因为巷道里有不能同时做的单而没选</summary>
    public bool Conflict { get; private set; }

    /// <returns>空 = 没有合规则的货位了</returns>
    public int? Take(WmsLaneWork kind, WmsPickStrategy strategy, Func<int, bool> allowed)
    {
        var found = _lanes
            .Select(l => (Lane: l, Index: l.Find(kind, allowed)))
            .Where(x => x.Index >= 0)
            .ToList();
        var open = found.Where(x => x.Lane.Allows(kind)).ToList();
        if (open.Count == 0)
        {
            Conflict |= found.Count > 0;
            return null;
        }
        var (lane, index) = strategy switch
        {
            WmsPickStrategy.Random => open[Random.Shared.Next(open.Count)],
            WmsPickStrategy.Spread => open.MinBy(x => x.Lane.Picks),
            _ => open.Find(x => x.Lane == _last) is { Lane: not null } same ? same : open[0]
        };
        lane.Take(index, kind);
        _last = lane;
        return lane.Stock.Cells[index];
    }

    /// <summary>单条巷道的占用与可用状态；单端巷道下标 0 为开口端，双端巷道两端均可进出</summary>
    private sealed record LaneStock(IReadOnlyList<int> Cells, bool Through, ImmutableArray<bool> Full, ImmutableArray<bool> Usable)
    {
        public LaneStock With(int index, bool full) => this with { Full = Full.SetItem(index, full) };

        public bool IsOpen(int index) =>
            !Full.AsSpan()[..index].Contains(true) || (Through && !Full.AsSpan()[(index + 1)..].Contains(true));
    }

    /// <param name="stock">已经下单的当作做完：要放的有货，要取的没货</param>
    /// <param name="free">有货、没有任务</param>
    /// <param name="work">巷道里还没做完的单有哪几种</param>
    private sealed class LaneState(LaneStock stock, bool[] free, WmsLaneWork work)
    {
        private WmsLaneWork _work = work;
        private bool _source;   // 这一批刚从这里选过移库的起点

        public LaneStock Stock { get; private set; } = stock;
        public int Picks { get; private set; }

        /// <summary>已有的单允不允许再下这一种。同一批移库的起点巷道不当终点，免得移回自己刚腾出来的格，或两条巷道互相对调</summary>
        public bool Allows(WmsLaneWork kind) => !(_source && kind == WmsLaneWork.MoveIn) && (_work & ~(kind switch
        {
            WmsLaneWork.In => WmsLaneWork.In | WmsLaneWork.MoveIn,
            WmsLaneWork.Out => WmsLaneWork.Out | WmsLaneWork.MoveOut,
            WmsLaneWork.MoveIn => WmsLaneWork.MoveIn | WmsLaneWork.MoveOut | WmsLaneWork.In,
            _ => WmsLaneWork.MoveOut | WmsLaneWork.MoveIn | WmsLaneWork.Out
        })) == 0;

        /// <summary>只看位置选一格，不管巷道里有哪些单；没有返回 -1</summary>
        public int Find(WmsLaneWork kind, Func<int, bool> allowed) => Puts(kind)
            ? Best(i => !Stock.Full[i] && Stock.Usable[i] && Stock.IsOpen(i) && !HasHole(Stock.With(i, true)), Depth, allowed)
            : Best(i => free[i] && Stock.Usable[i] && Stock.IsOpen(i), i => -Depth(i), allowed);

        public void Take(int index, WmsLaneWork kind)
        {
            Stock = Stock.With(index, Puts(kind));
            free[index] = false;
            _work |= kind;
            _source |= kind == WmsLaneWork.MoveOut;
            Picks++;
        }

        private static bool Puts(WmsLaneWork kind) => kind is WmsLaneWork.In or WmsLaneWork.MoveIn;

        private int Best(Func<int, bool> fits, Func<int, int> rank, Func<int, bool> allowed) =>
            Enumerable.Range(0, Stock.Full.Length)
                .Where(i => fits(i) && allowed(Stock.Cells[i]))
                .OrderByDescending(rank)
                .FirstOrDefault(-1);

        // 单端巷道 Cells[0] 在开口侧，下标越大越深；双端巷道越靠中间越深
        private int Depth(int index) => Stock.Through ? Math.Min(index, Stock.Full.Length - 1 - index) : index;

        private static bool HasHole(LaneStock stock) =>
            Enumerable.Range(0, stock.Full.Length).Any(i => !stock.Full[i] && stock.Usable[i] && !stock.IsOpen(i));
    }
}
