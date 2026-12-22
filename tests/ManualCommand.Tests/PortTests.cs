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
        check(PortGate.Drop(5, StationState.Goods, null) is { Code: TaskWait.PortGoods, NeedsHuman: false }, "放行：出口有货只提示，不算异常");
        check(PortGate.Drop(5, StationState.Logic, null) is { NeedsHuman: true } && PortGate.Drop(5, StationState.Unreadable, null) is { NeedsHuman: true }, "放行：逻辑有货没清、站台读不到要人处理");

        // ---------- 出入库轮流 ----------
        check(InOutTurn.Parse("2:1") == (2, 1) && InOutTurn.Parse(" 1 : 1 ") == (1, 1), "出入库比例：正确写法");
        check(new[] { null, "", "1", "0:1", "a:b", "1:2:3" }.All(x => InOutTurn.Parse(x) is null), "出入库比例：写错当没配");
        var t0 = new DateTime(2026, 12, 21);
        StrategyJob Job(string id, JobFlow flow, int priority = 0, bool ready = true) => new(id, 1, new PoseGoal(1, 1), new PoseGoal(1, 2), priority, t0, null, 1, JobStatus.New, new JobRequirement(), PreconditionsMet: ready, Flow: flow);
        string Order((int, int) ratio, InOutTurn turn, params StrategyJob[] jobs) =>
            string.Concat(InOutTurn.Order(jobs, ratio, new Dictionary<int, InOutTurn> { [1] = turn }).Select(j => j.JobId));
        StrategyJob I(string id) => Job(id, JobFlow.In);
        StrategyJob O(string id) => Job(id, JobFlow.Out);
        check(Order((1, 1), default, I("a"), I("b"), I("c"), O("x"), O("y")) == "axbyc", "出入库轮流：1:1 一进一出，先下单的在前，多出来的接着做");
        check(Order((1, 1), new(0, true), I("a"), O("x")) == "xa", "出入库轮流：上一单是入库，先派出库");
        check(Order((2, 1), default, I("a"), I("b"), I("c"), I("d"), O("x"), O("y")) is var two && two.Take(3).Count(c => c is 'x') == 1 && two.Take(6).Count(c => c is 'x' or 'y') == 2, "出入库轮流：2:1");
        check(Order((1, 1), new(0, true), I("a"), I("b")) == "ab", "出入库轮流：只有入库时全给入库");
        check(Order((1, 1), new(0, true), Job("a", JobFlow.In, 9), O("x")) == "ax", "出入库轮流：优先级高的单仍然在前");
        check(Order((1, 1), new(0, true), I("a"), Job("x", JobFlow.Out, 0, false), O("y")) == "yxa", "出入库轮流：现在派不了的单不占轮次");
        var many = Enumerable.Range(0, 20).Aggregate(default(InOutTurn), (t, _) => t.After(JobFlow.In, (1, 1)));
        check(many.After(JobFlow.Out, (1, 1)).After(JobFlow.Out, (1, 1)).Next == JobFlow.In, "出入库轮流：长时间只有入库，出库来了也不连着补很多单");
    }
}
