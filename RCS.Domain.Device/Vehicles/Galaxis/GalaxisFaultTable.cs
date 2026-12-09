#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
using System.Text.Json;

namespace Kean.Domain.Device.Vehicles.Galaxis;

/// <summary>
/// shk：Galaxis 告警码表（D-10）：由《报警详细描述.xlsx》生成的嵌入资源 GalaxisFaultCodes.json（编号 = 字节 × 8 + 位 + 1，与 GalaxisCodec.FaultBits 同一口径）。
/// shk：warningOnly = 只提示、不当停车故障的码（默认：电量低、直行轮 / 顶升轮需保养），可由 Kernel:Galaxis:WarningOnlyCodes 覆盖；
/// shk：作用逻辑：这些码若当故障上报，内核会冻结车辆（电量低时车本该去充电），所以只记日志【迁移方案§2.3.11 D-10】
/// </summary>
public static class GalaxisFaultTable {
    private static readonly Lazy<(Dictionary<int, string> Codes, int[] WarningOnly)> _table = new(Load);

    /// <summary>shk：码 → 说明</summary>
    public static IReadOnlyDictionary<int, string> Codes => _table.Value.Codes;
    /// <summary>shk：默认只提示的码</summary>
    public static IReadOnlyList<int> DefaultWarningOnly => _table.Value.WarningOnly;

    private static (Dictionary<int, string>, int[]) Load() {
        // 码表 JSON 仍是 RCS.Domain.Kernel.csproj 的嵌入资源（约束：不改 csproj；改 csproj 时应把资源移到 Device 项目并改回 typeof(GalaxisFaultTable)）
        var asm = typeof(Kean.Domain.Kernel.KernelHost).Assembly;
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("GalaxisFaultCodes.json", StringComparison.Ordinal));
        if (name == null) return (new Dictionary<int, string>(), Array.Empty<int>());
        using var s = asm.GetManifestResourceStream(name)!;
        using var doc = JsonDocument.Parse(s);
        var codes = doc.RootElement.GetProperty("codes").EnumerateObject().ToDictionary(p => int.Parse(p.Name), p => p.Value.GetString() ?? "");
        var warn = doc.RootElement.TryGetProperty("warningOnly", out var w) ? w.EnumerateArray().Select(e => e.GetInt32()).ToArray() : Array.Empty<int>();
        return (codes, warn);
    }
}
