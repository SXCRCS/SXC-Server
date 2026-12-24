using System.Reflection;
using System.Runtime.CompilerServices;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>真实的 appsettings.json → KernelOptions → 换层参数（数据库字典用假数据）。</summary>
static class ConfigTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        string file = Path.Combine(Path.GetDirectoryName(Here())!, "../../RCS.Presentation.Rest/appsettings.json");
        async Task<(LayerConfig Config, List<string> Warnings)> Load(Dictionary<string, string?> extra)
        {
            var options = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(file)).AddInMemoryCollection(extra).Build().GetSection("Kernel").Get<KernelOptions>()!;
            var log = new ListLogger();
            var maps = DispatchProxy.Create<ISiteMapService, FakeMaps>();
            var lc = await new LegacyDictConfigAdapter(maps, options, log).BuildLayerConfigAsync(new LayerConfig(AllowChangeLayer: true, LayerRebalanceEnabled: true), World.Map(3), null!);
            (StrategyConfig.Default() with { Layer = lc }).Validate();
            return (lc, log.Warnings);
        }
        var (normal, _) = await Load([]);
        check(normal is { CrossLayerOrderDelaySec: 600, CrossLayerWaitSec: 300, EvalPeriodSeconds: 20, DebounceSeconds: 60, MinStaySeconds: 300, MaxConcurrentMoves: 2, MaxVehiclesPerLayer: 7, AllowChangeLayerSoc: 45 },
            "appsettings.json 的换层参数和旧字典能正确读入");
        var (caps, warnings) = await Load(new() { ["Kernel:Layer:MaxVehicles:1"] = "3", ["Kernel:Layer:MaxVehicles:3"] = "1", ["Kernel:Layer:MaxVehicles:99"] = "2", ["Kernel:Layer:MaxVehicles:2"] = "-1" });
        check(caps.MaxVehicles is { Count: 3 } m && m[1] == 3 && m[2] == 2 && m[3] == 1, "每层车数上限按层号读入，没写或写错的层按默认 2 台");
        check(normal.MaxVehicles is { Count: 3 } all && all.Values.All(n => n == 2), "上限一个都不填：每层默认 2 台");
        check((await Load(new() { ["Kernel:Layer:DefaultMaxVehicles"] = "0" })).Config.MaxVehicles is null, "默认上限设 0：不限");
        check(warnings.Count(x => x.Contains("MaxVehicles")) == 2, "无效的上限项写告警日志");
        var ev = new ConfigurationBuilder().AddJsonFile(Path.GetFullPath(file)).AddInMemoryCollection(new Dictionary<string, string?> { ["Kernel:Evasion:TrackSeconds"] = "7" }).Build().GetSection("Kernel").Get<KernelOptions>()!.Evasion;
        check(ev == new Kean.Domain.Kernel.Models.EvasionConfig { TrackSeconds = 7 }, "避让系数能从 appsettings.json 读入，没改过的和代码默认值一致");
    }

    private static string Here([CallerFilePath] string path = "") => path;

    public class FakeMaps : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name == nameof(ISiteMapService.LoadDictAsync)
            ? Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["允许换层电量"] = "45", ["MaxVehiclesPerLayer"] = "7", ["reservedVehicleLayer"] = "1;2;3" })
            : throw new NotSupportedException(method.Name);
    }

    private sealed class ListLogger : ILogger<LegacyDictConfigAdapter>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format) { if (level == LogLevel.Warning) Warnings.Add(format(state, e)); }
    }
}
