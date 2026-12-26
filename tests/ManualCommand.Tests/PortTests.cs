using Kean.Domain.Device.Checks;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Infrastructure.Connection.Kernel;

/// <summary>站台取放货检测、放货口放行、出入库轮流：纯规则。跑真实内核的用例在 PickupTests.PortsAsync</summary>
static class PortTests
{
    public static void Run(Action<bool, string> check)
    {
        // ---------- 检测规则补站台号 ----------
        check(SendCheckRules.ForStation("D-;I;L-", "12034") == "D-12034;I12034;L-12034", "检测规则：放货的补上站台号");
        check(SendCheckRules.ForStation("D;I", "12033") == "D12033;I12033", "检测规则：取货的补上站台号");
        check(SendCheckRules.ForStation("D-; D.4.3 ;L-", "12034") == "D-12034; D12034.4.3 ;L-12034", "检测规则：带位的写法");
        check(SendCheckRules.ForStation("D-12035;I", "12034") == "D-12035;I12034" && SendCheckRules.ForStation("", "1") == "", "检测规则：已写设备号的不动，空的不查");

        check(StationCheckProvider.RuleOf("D;I", "12033") == "D12033;I12033" && StationCheckProvider.RuleOf("", null) == "" && StationCheckProvider.RuleOf("D;I", null) == StationCheckProvider.NoStation, "检测规则：没配规则不查；站台格没填设备号不放行");

        // ---------- 不满足的项归成一个原因 ----------
        static SendCheck.Failure Fail(string text, bool unreadable = false) => new(SendCheck.Parse(text, []).Single(), text, unreadable);
        check(StationCheckProvider.StateOf([]) == StationState.Ready, "检测结果：全满足 = 可以");
        check(StationCheckProvider.StateOf([Fail("D-12034"), Fail("L-12034")]) == StationState.Goods, "检测结果：有货优先于逻辑有货");
        check(StationCheckProvider.StateOf([Fail("L-12034")]) == StationState.Logic, "检测结果：只剩逻辑有货");
        check(StationCheckProvider.StateOf([Fail("D12033")]) == StationState.Empty, "检测结果：取货时没货");
        check(StationCheckProvider.StateOf([Fail("I12034"), Fail("L-12034")]) == StationState.Busy && StationCheckProvider.StateOf([Fail("D12034.4.3")]) == StationState.Busy, "检测结果：不空闲、不允许放货");
        check(StationCheckProvider.StateOf([Fail("D-12034", true)]) == StationState.Unreadable && StationCheckProvider.StateOf([new(null, "写错")]) == StationState.Unreadable, "检测结果：读不到、规则写错都不放行");

        // ---------- 放行 ----------
        check(PortGate.Drop(5, StationState.Ready, null) is null && PortGate.Drop(5, StationState.Ready, 7) is { Code: TaskWait.PortCar, RmsId: 7 }, "放行：站台能放、口里没有车才进");
        check(PortGate.Drop(5, StationState.Goods, null) is { Code: TaskWait.PortGoods }, "放行：出口有货，等取走");
        check(PortGate.Drop(5, StationState.Logic, null) is { Code: TaskWait.PortLogic } && PortGate.Drop(5, StationState.Unreadable, null) is { Code: TaskWait.PortError }, "放行：逻辑有货没清、站台读不到分开提示");


        // ---------- 出入库轮流 ----------
        check(InOutTurn.Parse("2:1:3") == (2, 1, 3) && InOutTurn.Parse(" 1 : 1 ") == (1, 1, 0), "入库、出库、移库比例：正确写法，只写两项时移库不参与");
        check(new[] { null, "", "1", "0:1", "a:b", "1:2:0", "1:1:1:1" }.All(x => InOutTurn.Parse(x) is null), "出入库比例：写错当没配");
        var t0 = new DateTime(2026, 12, 21);
        StrategyJob Job(string id, JobFlow flow, int priority = 0, bool ready = true) => new(id, 1, new PoseGoal(1, 1), new PoseGoal(1, 2), priority, t0, 1, JobStatus.New, PreconditionsMet: ready, Flow: flow);
        var (even, pair) = ((1, 1, 1), (1, 1, 0));
        var afterIn = default(InOutTurn).After(JobFlow.In, pair);   // 上一单是入库
        string Order((int, int, int) ratio, InOutTurn turn, params StrategyJob[] jobs) =>
            string.Concat(InOutTurn.Order(jobs, ratio, new Dictionary<int, InOutTurn> { [1] = turn }).Select(j => j.JobId));
        StrategyJob I(string id) => Job(id, JobFlow.In);
        StrategyJob O(string id) => Job(id, JobFlow.Out);
        StrategyJob M(string id) => Job(id, JobFlow.Move);
        check(Order(pair, default, I("a"), I("b"), I("c"), O("x"), O("y")) == "axbyc", "出入库轮流：1:1 一进一出，先下单的在前，多出来的接着做");
        check(Order(pair, afterIn, I("a"), O("x")) == "xa", "出入库轮流：上一单是入库，先派出库");
        check(Order((2, 1, 0), default, I("a"), I("b"), I("c"), I("d"), O("x"), O("y")) is var two && two.Take(3).Count(c => c is 'x') == 1 && two.Take(6).Count(c => c is 'x' or 'y') == 2, "出入库轮流：2:1");
        check(Order(pair, afterIn, I("a"), I("b")) == "ab", "出入库轮流：只有入库时全给入库");
        check(Order(pair, afterIn, Job("a", JobFlow.In, 9), O("x")) == "ax", "出入库轮流：优先级高的单仍然在前");
        check(Order(pair, afterIn, I("a"), Job("x", JobFlow.Out, 0, false), O("y")) == "yxa", "出入库轮流：现在派不了的单不占轮次");
        var many = Enumerable.Range(0, 20).Aggregate(default(InOutTurn), (t, _) => t.After(JobFlow.In, pair));
        check(many.After(JobFlow.Out, pair).After(JobFlow.Out, pair).Next([JobFlow.In, JobFlow.Out]) == JobFlow.In, "出入库轮流：长时间只有入库，出库来了也不连着补很多单");
        check(Order(even, default, M("m"), M("n"), O("x"), O("y"), I("a"), I("b")) == "axmbyn", "三种都有活：1:1:1 轮着派，不管哪种先下单");
        check(Order((2, 1, 1), default, I("a"), I("b"), I("c"), I("d"), O("x"), O("y"), M("m"), M("n")) is var four && Enumerable.Range(0, 2).All(k => four.Skip(k * 4).Take(4).Count(c => c < 'e') == 2 && four.Skip(k * 4).Take(4).Count(c => c >= 'x') == 1), $"三种都有活：2:1:1 每 4 单里入库 2 单、出库和移库各 1 单（{Order((2, 1, 1), default, I("a"), I("b"), I("c"), I("d"), O("x"), O("y"), M("m"), M("n"))}）");
        check(Order(even, default, M("m"), M("n"), O("x"), O("y")) == "xmyn", "没有入库：车全给出库和移库，不给入库留");
        check(Order(pair, default, M("m"), O("x"), I("a"), M("n")) == "maxn", "只写两项：移库不参与，留在原来的位置");
        check(Order(even, default, I("a"), O("x"), M("m"), M("n") with { Awaited = true }) == "naxm", "通道深浅在比例前面：别的种类在等的那张移库先派，剩下的再按比例");
        var moves = Enumerable.Range(0, 20).Aggregate(default(InOutTurn), (t, _) => t.After(JobFlow.Move, even));
        check(Order(even, moves, M("m"), M("n"), M("o"), O("x"), O("y"), I("a"), I("b")).IndexOfAny(['m', 'n', 'o']) <= 4, "长时间只有移库，入库、出库来了也不连着补很多单");
    }
}
