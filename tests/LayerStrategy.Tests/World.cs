using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Strategies;

/// <summary>测试用的快照、车、任务。每层 20 × 10 格。</summary>
static class World
{
    public const int W = 20, H = 10;
    public static int Cell(int layer, int i) => (layer - 1) * W * H + i;

    public static SiteMap Map(int layers) => new(W, H,
        Enumerable.Range(0, layers * W * H).Select(i => new CellMeta(i, i % (W * H) % W, i % (W * H) / W, CellType.Road)).ToArray(),
        Layers: Enumerable.Range(1, layers).ToList(),
        Facilities: [new FacilityResource(ResourceKind.Lift, 1, "L1", Enumerable.Range(1, layers).Select(l => new CellRef(l, 0)).ToList(), LiftSecPerLayer: 5, LiftFixedSec: 10)]);

    public static StrategyVehicle Car(int id, int layer) => new(id, "m", 1, VehicleState.Idle, new Pose(layer, Cell(layer, 100 + id), TravelAxis.Main),
        new MotionContext(TravelAxis.Main, HeightState.Low, LoadState.Empty, true, 1), null, null, 1, VehicleBlock.None, null, "t", new VehicleCapability(), null, null);

    public static StrategyJob Job(string id, int layer, DateTime order) => new(id, 1, new PoseGoal(layer, Cell(layer, 30)), new PoseGoal(layer, Cell(layer, 50)),
        0, order, 1, JobStatus.New);

    public static StrategySnapshot Snap(DateTime now, IReadOnlyList<StrategyVehicle> cars, IReadOnlyList<StrategyJob> jobs) =>
        new("s", 1, 1, 100, now, 1000, SiteRunState.Running, cars, jobs, [], [], [], [], new DispatchBudget(), ShortLayers: Enumerable.Range(1, 20).ToHashSet());   // 防抖都算满了；测防抖的自己改 ShortLayers
}

/// <summary>固定耗时的试算：本层到取货点 30 秒，跨层 = 到梯 30 + 乘梯 10 + 5 × 层差 + 出梯到取货点 30；送货 60 秒。</summary>
class FakePlanner : ITrialPlanner
{
    public static int Empty(int from, int to) => from == to ? 30 : 70 + 5 * Math.Abs(from - to);
    public TrialResult Plan(int rmsId, Pose from, PoseGoal goal, MotionContext ctx, int startTick, SearchLimit limit) => Trip(from, goal, startTick);
    public TrialResult StaticDuration(string modelId, double multiplier, Pose from, PoseGoal goal, MotionContext ctx, SearchLimit limit) => Trip(from, goal, 0);
    private static TrialResult Trip(Pose from, PoseGoal goal, int start) =>
        new(TrialStatus.Ok, Empty(from.Layer, goal.Layer), start + Empty(from.Layer, goal.Layer), new Pose(goal.Layer, goal.CellIdx, TravelAxis.Main), 1, 1);
    public virtual JobTrialResult PlanJob(JobTrialRequest r, SearchLimit limit)
    {
        int t1 = Empty(r.From.Layer, r.Pickup.Layer);
        return new JobTrialResult(TrialStatus.Ok, r.StartTick + t1 + 60, new Pose(r.Dropoff.Layer, r.Dropoff.CellIdx, TravelAxis.Main), 1, 1);
    }
    public long? LowerBoundTicks(int rmsId, Pose from, PoseGoal goal, LoadState load) => Empty(from.Layer, goal.Layer);
    public long? JobLowerBoundTicks(JobTrialRequest r) => Empty(r.From.Layer, r.Pickup.Layer) + 60;
}

/// <summary>这几台车试算走不通，其余同 FakePlanner</summary>
sealed class BadCarPlanner(int[] bad) : FakePlanner
{
    public override JobTrialResult PlanJob(JobTrialRequest r, SearchLimit limit) => base.PlanJob(r, limit) is var ok && bad.Contains(r.RmsId) ? ok with { Status = TrialStatus.Infeasible } : ok;
}
