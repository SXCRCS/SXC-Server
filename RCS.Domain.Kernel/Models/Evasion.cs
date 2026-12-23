using Kean.Domain.Kernel.Enums;
namespace Kean.Domain.Kernel.Models;

// 避让契约（docs/避让综合设计.md 第 2、3 节）：空闲让位、驮货等待、满电离桩、顶死退让共用一个选点方法（EvasionService.RankSpots），
// 代价统一折算成秒，越小越好。这里只放数据与接口。

/// <summary>避让决策日志等级：关闭 = 只在无法避让时告警；摘要 = 选了谁 + 代价；完整 = 全部候选与放弃理由</summary>
public enum EvasionLogDetail { None, Summary, Full }

/// <summary>避让系数（appsettings 的 Kernel:Evasion 节），单位都是秒</summary>
public record EvasionConfig
{
    /// <summary>粗算排好序后，一次精算几个候选；都不行才往后再取一批</summary>
    public int PlanBatch { get; init; } = 8;
    /// <summary>一次选点最多精算几条路线</summary>
    public int MaxPlans { get; init; } = 40;
    /// <summary>和别的车剩余路线同向重叠，每格</summary>
    public double SameWaySeconds { get; init; } = 1;
    /// <summary>和别的车剩余路线相向重叠，每格</summary>
    public double HeadOnSeconds { get; init; } = 20;
    /// <summary>停在轨道上（只在顶死时短停）</summary>
    public double TrackSeconds { get; init; } = 30;
    /// <summary>停在预留货位（自由避让点）少算多少</summary>
    /// <summary>停在两头通的通道里（会挡住别人穿行）</summary>
    public double ThroughLaneSeconds { get; init; } = 5;
    /// <summary>周围 2 格内每台车</summary>
    public double NeighborSeconds { get; init; } = 5;
    /// <summary>停在还没派车的任务要用的通道里：别处有点就不去，都占满时才用，任务来了再挪走</summary>
    public double PendingLaneSeconds { get; init; } = 60;
    // ---------- 谁退让：退让负担 R = 载货系数 × 停点代价 + 加分，最小的退 ----------
    /// <summary>载货车的停点代价乘几倍</summary>
    public double LoadedFactor { get; init; } = 2;
    /// <summary>载货车另加</summary>
    public double LoadedSeconds { get; init; } = 20;
    /// <summary>优先级每高一级加多少（最多算 3 级）</summary>
    public double PrioritySeconds { get; init; } = 30;
    /// <summary>任务下单后每等 1 分钟加多少，加到 WaitMaxSeconds 为止</summary>
    public double WaitSecondsPerMinute { get; init; } = 3;
    public double WaitMaxSeconds { get; init; } = 30;
    /// <summary>离终点不到 NearGoalWithinSeconds 时按比例加，到终点加满</summary>
    public double NearGoalSeconds { get; init; } = 30;
    public double NearGoalWithinSeconds { get; init; } = 120;
    /// <summary>最近 10 分钟每退让过一次加多少</summary>
    public double RecentEvadeSeconds { get; init; } = 15;
    /// <summary>都退不了时最多向外扩散几层（让挡住退路的车先走开）；0 = 不扩散</summary>
    public int OutwardLayers { get; init; } = 3;
    /// <summary>路线分散：经过一个别的车正要走的格，按多走几格算（老算法是 1 格）。有别的路就分开走，绕路最多也只多走这么多；0 = 都走最快的</summary>
    public double SpreadRatio { get; init; } = 0.5;
    // ---------- 软单向：默认不启用，系统只给建议 ----------
    /// <summary>人工确认启用的路段和放行方向，"起点格码>终点格码"，分号隔开；逆向不禁止，只加 OneWaySeconds。效果变差自动停用</summary>
    public string OneWay { get; init; } = "";
    /// <summary>逆向走完一个单向路段加多少</summary>
    public double OneWaySeconds { get; init; } = 20;
    // ---------- 预留货位建议 ----------
    /// <summary>退让要开这么久以上才有地方停，算附近没有空位</summary>
    public double ReserveNearSeconds { get; init; } = 30;
    /// <summary>某路段每天退让耽误超过多少秒、又多半是附近没有空位，就建议在旁边的通道口加 1 个预留货位</summary>
    public double ReserveDelaySeconds { get; init; } = 300;
    public EvasionLogDetail LogDetail { get; init; } = EvasionLogDetail.Summary;
}

/// <summary>驮着货的车在做的单</summary>
public sealed record HeldJob(string JobId, long ClaimVersion);

/// <summary>派车层告诉内核的任务占用（全局格号），内核选停点时用：正在做的任务要用的格（不能停）、还没派车的（尽量不停）、预留货位；Pinned = 停着、但不能叫它让路的车；Holding = 驮着货等终点的车和它在做的单，停着没事，可以叫它让</summary>
public sealed record TrafficPlan(IReadOnlySet<int> Active, IReadOnlySet<int> Pending, IReadOnlySet<int> Reserved, IReadOnlySet<int>? Pinned = null, IReadOnlyDictionary<int, HeldJob>? Holding = null)
{
    public static TrafficPlan Empty { get; } = new(new HashSet<int>(), new HashSet<int>(), new HashSet<int>());
}

/// <summary>一个路段（用段里最小的格号当编号）的避让统计：退让次数、退让耽误秒数、相向次数、正向 / 逆向经过的车次、附近没有空位可退的次数、
/// 停等秒数（有路线，停下来等别的车）、排队秒数（没有路线，等路空出来）。三种秒数不重复算；建议只看退让，不看停等和排队</summary>
public sealed record SegmentStat(int Segment, int Evades = 0, double DelaySeconds = 0, int HeadOn = 0, int Forward = 0, int Backward = 0, int NoSpot = 0, double HoldSeconds = 0, double QueueSeconds = 0);

/// <summary>一个路段一天的统计。OneWay = 当时单向是不是启用着；From、To = 路段两头的格码；Advice = 系统的建议，"oneWay:起点>终点"、"stopped:起点>终点"（单向已自动停用）、"reserve:格码"，分号隔开，页面按语言翻译</summary>
public sealed record SegmentDay(DateTime Day, SegmentStat Stat, bool OneWay, string? From = null, string? To = null, string? Advice = null);

/// <summary>一次候选生成请求。Blocked = 开不过去的格（别的车占着、隔离、提升机；载货车另加有货的格）</summary>
public record EvasionRequest(Pose SelfPose, LoadState Load, HeightState Height, IReadOnlySet<int> Blocked);

/// <summary>一个候选：能开到的格 + 静态步数</summary>
public record EvasionCandidate(int CellIdx, int Hops);

/// <summary>避让候选生成器：契约在内核，实现在适配层。只管本层哪些格按车型动作开得到，能不能停由内核判</summary>
public interface IEvasionCandidateGenerator {
    IReadOnlyList<EvasionCandidate> GenerateEvasionCandidates(SiteMap map, EvasionRequest request);
}
