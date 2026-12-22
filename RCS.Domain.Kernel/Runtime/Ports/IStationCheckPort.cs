namespace Kean.Domain.Kernel.Runtime;

/// <summary>站台现在能不能取 / 放：Ready = 能；其余是不能的原因</summary>
public enum StationState
{
    Ready,
    Goods,        // 要放货，站台有货
    Logic,        // 要放货，站台没货、只剩逻辑有货
    Empty,        // 要取货，站台没货
    Busy,         // 设备不空闲、不允许放货等，或者还没读到
    Unreadable,   // 读不到设备，或检测规则写错
}

/// <summary>要查的一项：任务到这个站台取货（Drop = false）或放货（Drop = true）</summary>
public sealed record StationCheckRequest(long TaskNo, string CellCode, bool Drop);

public sealed record StationResult(StationState State, string? Detail = null);

/// <summary>站台取放货检测（规则见 Kernel:Port）：现读设备，每一项都有结果</summary>
public interface IStationCheckPort
{
    Task<IReadOnlyDictionary<StationCheckRequest, StationResult>> CheckAsync(IReadOnlyList<StationCheckRequest> items);
}
