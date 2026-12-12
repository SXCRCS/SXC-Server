namespace Kean.Domain.Kernel.Repositories;

public interface ISimulationResetStore
{
    Task<bool> IsAdminAsync(int userId, CancellationToken ct);
    Task ValidateAsync(string site, bool full, CancellationToken ct);
    Task<string> ResetAsync(string site, bool full, int userId, CancellationToken ct);
}

public sealed class ResetRejectedException(string reason) : Exception(reason);
