using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Adapters;
// shk：迁自 kernel-demo Scheduling.Contracts/Evasion.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Models，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Models;

// yzc: 避让模块契约（方案 v0.7E §11.1、§11.2）。只放数据与接口，不带行为（方案 §0.1）：
// yzc: 契约在内核侧定义（候选生成器接口 + 配置），实现在适配层（四向车 / AGV 各自的候选生成），评分器在内核。

/// <summary>yzc: 避让决策日志等级（方案 §11.1）：关闭 = 只在无候选 / 降级链失败 / 无法避让时告警；摘要 = 选了谁 + 评分 + 一句理由；完整 = 全部候选、分量拆解、放弃理由、降级链每一步</summary>
public enum EvasionLogDetail { None, Summary, Full }

/// <summary>
/// yzc: 降级链的一级（方案 §11.3）：母轨原点搜索半径内的空位 → 跳轨点 → 换层口 → 请求作业重排 → 告警等人工。
/// yzc: 前三级由候选生成器产出候选；后两级没有候选，由内核执行（发请求 / 发告警），内核不自行取消作业（§9.2 级别 4）。
/// </summary>
public enum EvasionStage { MotherRail, JumpRail, ChangeLayer, RequestJobResequence, Alarm }

/// <summary>
/// yzc: 避让评分权重（方案 §11.2）：全部从配置读，代码里不留系数；默认值只是现场经验值（"步数乘 2""相向加 200"）。
/// yzc: 评分越低越好；CellTypeBonus 是奖励项（目标在专用避让区时扣分）。
/// </summary>
public record EvasionScoringWeights(
    double PathSteps = 2.0,                  // yzc: 每走一步
    double Congestion = 10.0,                // yzc: 目标附近每有一格被他车占着
    double ZoneHeat = 5.0,                   // yzc: 目标附近他车剩余路线经过的次数（区域热度）
    double RetreatDist = 1.0,                // yzc: 目标比当前位置离原终点远出的格数（往回退）
    double ConflictDist = 5.0,               // yzc: 目标离冲突格不足 ConflictClearCells 的格数（退得不够开）
    double RelativeHeat = 3.0,               // yzc: 目标热度 − 当前位置热度（退到更热的地方加分，更冷减分）
    double PreferredMaxStepsPenalty = 20.0,  // yzc: 步数超过 PreferredMaxSteps 的每一步
    double HeadOnPenalty = 200.0,            // yzc: 途中与他车剩余路线相向的每一步
    double LockOverlapPenalty = 100.0,       // yzc: 途中进入他车持有方向锁的每一条巷道
    double CellTypeBonus = 30.0);            // yzc: 目标在专用避让区（奖励，扣分）

/// <summary>
/// yzc: 避让配置（方案 §4.1 SiteMap.EvasionConfig、§11.1~§11.5）：搜索半径、降级链、最大步数、日志等级、评分权重、巡检节拍都在这里，
/// yzc: 不写死 8/11/20 之类的半径。null 的集合按空处理。
/// </summary>
public record EvasionConfig(
    int SearchRadius = 6,                              // yzc: 母轨原点搜索半径（按车型合法动作计的步数）
    int MaxCandidatesPerStage = 8,                     // yzc: 每级最多交给内核试算的候选数（离得近的优先）
    int PreferredMaxSteps = 8,                         // yzc: 期望最大步数，超出按 PreferredMaxStepsPenalty 计
    int ConflictClearCells = 3,                        // yzc: 目标离冲突格至少要这么远才算让开
    int HeatRadius = 2,                                // yzc: 拥堵 / 热度统计半径（曼哈顿距离）
    IReadOnlyList<EvasionStage>? DegradeChain = null,  // yzc: 降级链；null = 默认 母轨 → 跳轨 → 换层 → 请求作业重排 → 告警
    IReadOnlyList<int>? JumpRailCells = null,          // yzc: 跳轨点（场地配置，demo 没有则这一级无候选）
    IReadOnlyList<int>? LayerChangeCells = null,       // yzc: 换层口（单层场地为空，这一级无候选）
    IReadOnlyList<int>? PreferredCells = null,         // yzc: 专用避让区（AGV 避让区 / 现场划定的让车位）
    bool AllowStorageCells = false,                    // yzc: 能否退进货位：货位有没有货是业务知识，默认不退（保守）
    EvasionLogDetail LogDetail = EvasionLogDetail.Summary,
    EvasionScoringWeights? Weights = null,             // yzc: null = 默认权重
    int IdlePatrolEveryTicks = 30);                    // yzc: 空闲车挡路巡检节拍（附录 A #33，业务层用，§11.5）

/// <summary>
/// yzc: 一次候选生成请求（方案 §11.1 输入 = 场地配置 + 地图快照 + 车辆状态与占用的只读视图，不查库）。
/// yzc: OccupiedByOthers = 他车执行期占用（含冻结车、空闲车、隔离格），候选与搜索都不经过；
/// yzc: AvoidCells = 不能当停点的格（阻塞方 / 环内其他车的剩余路线、他车排队目标），可经过但不能停。
/// </summary>
public record EvasionRequest(
    int SelfRmsId,
    Pose SelfPose,
    LoadState Load,
    EvasionStage Stage,
    int? BlockerRmsId,
    int? ConflictCell,
    int? GoalCell,
    IReadOnlySet<int> OccupiedByOthers,
    IReadOnlySet<int> AvoidCells,
    IReadOnlySet<int> KeyCells,
    EvasionConfig Config,
    // yzc: 避让规格 §1.1 批次 A：本次搜索的真实顶升高度（与 Load 一样固定为输入），候选生成按它展开动作，不再写死 Low
    HeightState Height = HeightState.Low);

/// <summary>yzc: 一个避让候选：目标位姿 + 出自降级链哪一级 + 静态步数（只用于排序截断，真实代价由内核规划后评分）</summary>
public record EvasionCandidate(Pose Pose, EvasionStage Stage, int Hops);

/// <summary>
/// yzc: 避让候选生成器契约（方案 §11.1）：契约在内核，实现在适配层；内核只要"候选"，不关心母轨、跳轨怎么找。
/// yzc: demo 规划在单写者锁内同步执行，所以是同步接口（方案原文为异步，换异步时只改这里与调用点）。
/// yzc: 只做静态判断（车型能否到、格能不能停、是否被他车占着），不判时间窗冲突——那由内核规划器负责。
/// </summary>
public interface IEvasionCandidateGenerator {
    IReadOnlyList<EvasionCandidate> GenerateEvasionCandidates(SiteMap map, EvasionRequest request);
}
