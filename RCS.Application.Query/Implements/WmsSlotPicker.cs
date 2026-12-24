#nullable enable
using Kean.Application.Query.ViewModels;
using Kean.Domain.Kernel.Simulation;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Kean.Application.Query.Implements;

/// <summary>
/// 按 WMS 的规则一格一格选货位，选过的当作已经下单：
/// 入库放下后，巷道里的空位都还要到得了，不留空洞；有货没出完的巷道不入库，取走后会空出一格。
/// 出库只取到得了的；外侧的货没有出库任务时挡着里侧，所以先出外侧。
/// 依赖快照已把单端尽头巷道归一化为 Cells[0] 在开口一侧。
/// </summary>
public sealed class WmsSlotPicker
{
    private readonly List<LaneState> _lanes;
    private LaneState? _last;

    /// <param name="snapshot">内核只读快照（巷道开口方向已归一化）</param>
    /// <param name="layer">楼层</param>
    /// <param name="incoming">已有待入库任务的格</param>
    /// <param name="leaving">已有待出库任务的格</param>
    public WmsSlotPicker(WmsSimulationKernelSnapshot snapshot, int layer, IReadOnlySet<int> incoming, IReadOnlySet<int> leaving)
    {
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
                lane.Cells.Any(leaving.Contains));
        })];
    }

    /// <returns>空 = 没有合规则的货位了</returns>
    public int? Take(bool incoming, WmsPickStrategy strategy, Func<int, bool> allowed)
    {
        var open = _lanes
            .Select(l => (Lane: l, Index: incoming ? l.FindEmpty(allowed) : l.FindGoods(allowed)))
            .Where(x => x.Index >= 0)
            .ToList();
        if (open.Count == 0) return null;
        var (lane, index) = strategy switch
        {
            WmsPickStrategy.Random => open[Random.Shared.Next(open.Count)],
            WmsPickStrategy.Spread => open.MinBy(x => x.Lane.Picks),
            _ => open.Find(x => x.Lane == _last) is { Lane: not null } same ? same : open[0]
        };
        lane.Take(index, incoming);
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
    /// <param name="leaving">有货没出完</param>
    private sealed class LaneState(LaneStock stock, bool[] free, bool leaving)
    {
        private bool _leaving = leaving;

        public LaneStock Stock { get; private set; } = stock;
        public int Picks { get; private set; }

        public int FindEmpty(Func<int, bool> allowed) => _leaving ? -1
            : Best(i => !Stock.Full[i] && Stock.Usable[i] && Stock.IsOpen(i) && !HasHole(Stock.With(i, true)), Depth, allowed);

        public int FindGoods(Func<int, bool> allowed) =>
            Best(i => free[i] && Stock.Usable[i] && Stock.IsOpen(i), i => -Depth(i), allowed);

        public void Take(int index, bool incoming)
        {
            Stock = Stock.With(index, incoming);
            free[index] = false;
            _leaving |= !incoming;
            Picks++;
        }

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
