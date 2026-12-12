using System.Threading;

namespace Kean.Domain.Shared;

// 仅在本进程模拟重置期间阻止取单与清理交错。
public static class SimulationIntake
{
    public static SemaphoreSlim Gate { get; } = new(1, 1);
}
