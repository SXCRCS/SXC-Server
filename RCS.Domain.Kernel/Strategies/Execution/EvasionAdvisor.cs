using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies.Rules;

namespace Kean.Domain.Kernel.Strategies.Execution;

/// <summary>避让统计：定时写库，给出软单向和预留货位的建议。在后台做，不占执行器锁；同一时间只有一个，下面的字段只有它用</summary>
internal sealed class EvasionAdvisor(DispatchCoordinator co, StrategyConfig cfg, SiteMap map, IReadOnlyDictionary<string, IVehicleAdapter> models,
    IJobStore store, IMoveGateway gateway, Func<DateTime> nowUtc)
{
    private const int StatsSeconds = 60, StatsDays = 14, JudgeHours = 1;
    /// <summary>最近一次统计；停机时要等它做完</summary>
    public Task Running { get; private set; } = Task.CompletedTask;
    private RoadSegments? _segments;
    private Dictionary<int, bool> _oneWay = new();                       // 启用着的单向路段 → 是不是格号变大的方向
    private readonly Dictionary<int, string> _stopped = new();           // 本次运行里自动停用的单向路段 → 起点>终点
    private DateTime _statsNextUtc = DateTime.MinValue, _judgeNextUtc = DateTime.MinValue;
    private readonly HashSet<(DateTime, int)> _suggested = new();        // 今天已经建议过的路段

    public void Start()
    {
        var now = nowUtc();
        if (!co.Recovered || now < _statsNextUtc || !Running.IsCompleted) return;
        _statsNextUtc = now.AddSeconds(StatsSeconds);
        Running = Task.Run(() => RunAsync(now));
    }

    /// <summary>避让统计每分钟落库；每小时看一次近两周的数据：给出软单向、预留货位建议，已启用的单向效果变差就停用</summary>
    private async Task RunAsync(DateTime now)
    {
        var day = now.ToLocalTime().Date;
        try
        {
            if (_segments is null)
            {
                var segments = new RoadSegments(map, new SpotMap(map));
                foreach (var (from, to) in co.OneWay)
                    if (from != to && segments.Of(from) == segments.Of(to) && segments.CanBeOneWay(segments.Of(from))) _oneWay[segments.Of(from)] = to > from;
                    else co.AddAlarm($"软单向 {co.CodeOf(from)}>{co.CodeOf(to)} 不能启用：两格要在同一段直轨道里，两头都通");
                await gateway.SetOneWayAsync(_oneWay).ConfigureAwait(false);
                _segments = segments;   // 下发成了才记，没成的下一次再下发
            }
            var stats = await gateway.DrainEvasionStatsAsync().ConfigureAwait(false);
            if (stats.Count > 0) await store.AddEvasionStatsAsync(day, stats.Select(s => DayRow(day, s)).ToList()).ConfigureAwait(false);
            if (now < _judgeNextUtc) return;
            _judgeNextUtc = now.AddHours(JudgeHours);
            await AdviseAsync(day).ConfigureAwait(false);
        }
        catch (Exception ex) { co.AddAlarm($"避让统计没写上或没读出来：{ex.GetBaseException().Message}"); }   // 只供分析，不影响调度
    }

    /// <summary>看近两周的数据给建议：写进当天的统计行（避让热点页面显示），每个路段每天最多报一次警</summary>
    private async Task AdviseAsync(DateTime day)
    {
        var rows = await store.LoadEvasionStatsAsync(day.AddDays(-StatsDays)).ConfigureAwait(false);
        double cell = models.Values.First().GetDuration(new MoveAction(MoveKind.MoveStraight), new MotionContext(TravelAxis.Main, HeightState.Low, LoadState.Empty, false, 1)).TotalSeconds;
        var (suggest, stop) = SegmentAdvisor.OneWay(rows, s => _segments!.DetourCells(s) * cell, _oneWay);
        string Way(SegmentAdvisor.Verdict v) { var c = _segments!.CellsOf(v.Segment); return v.Forward ? $"{co.CodeOf(c[0])}>{co.CodeOf(c[^1])}" : $"{co.CodeOf(c[^1])}>{co.CodeOf(c[0])}"; }
        var texts = new List<(int Segment, string Text)>();
        if (stop.Count > 0)   // 下发成了才算停用，没成的下一次再判
        {
            var left = _oneWay.Where(x => stop.All(v => v.Segment != x.Key)).ToDictionary(x => x.Key, x => x.Value);
            await gateway.SetOneWayAsync(left).ConfigureAwait(false);
            _oneWay = left;
        }
        foreach (var v in stop)
        {
            _stopped[v.Segment] = Way(v);
            texts.Add((v.Segment, $"软单向 {Way(v)} 启用后更差（每天耽误 {v.Before:F0} → {v.After:F0} 秒），已自动停用，请从配置 Kernel:Evasion:OneWay 里删掉"));
        }
        var advice = _stopped.ToDictionary(x => x.Key, x => new List<string> { "stopped:" + x.Value });
        foreach (var v in suggest.Where(v => !_stopped.ContainsKey(v.Segment)))
        {
            advice[v.Segment] = ["oneWay:" + Way(v)];
            texts.Add((v.Segment, $"建议把路段设成单向 {Way(v)}：每天因相向退让耽误 {v.Before:F0} 秒，绕行只多走 {v.After:F0} 秒。确认后写进配置 Kernel:Evasion:OneWay，重启内核生效"));
        }
        // 相邻的几个路段会指向同一个通道口，后面的换下一个
        var taken = cfg.Layer.FreeParkingCells?.Values.SelectMany(x => x).ToHashSet() ?? new HashSet<int>();
        foreach (var (segment, delay) in SegmentAdvisor.Reserve(rows, (map.Evasion ?? new EvasionConfig()).ReserveDelaySeconds).OrderByDescending(x => x.Value))
        {
            if (_segments!.ReserveCell(segment, taken) is not { } spot) continue;
            taken.Add(spot);
            if (!advice.TryGetValue(segment, out var list)) advice[segment] = list = [];
            list.Add("reserve:" + co.CodeOf(spot));
            texts.Add((segment, $"建议把通道口 {co.CodeOf(spot)} 加为预留货位：路段 {co.CodeOf(_segments.CellsOf(segment)[0])} 每天退让耽误 {delay:F0} 秒，附近没有空位可退。确认后加进字典“自由避让点”，重启内核生效"));
        }
        await store.SetEvasionAdviceAsync(day, advice.Select(x => DayRow(day, new SegmentStat(x.Key)) with { Advice = string.Join(";", x.Value) }).ToList()).ConfigureAwait(false);
        foreach (var (_, text) in texts.Where(x => _suggested.Add((day, x.Segment))))
        {
            co.AddAlarm(text);
            await co.ManualCheckAsync(null, text).ConfigureAwait(false);
        }
        _suggested.RemoveWhere(x => x.Item1 != day);
    }

    private SegmentDay DayRow(DateTime day, SegmentStat s)
    {
        var c = _segments!.CellsOf(s.Segment);
        return new SegmentDay(day, s, _oneWay.ContainsKey(s.Segment), co.CodeOf(c[0]), co.CodeOf(c[^1]));
    }
}
