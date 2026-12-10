using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 调度内核运行期持久化端口（由 PersistentKernelStore 或 InMemoryKernelStore 实现）
/// </summary>
public interface IKernelStore
{
    Task SaveVehicleAsync(VehicleWrite write);
    Task SaveLeaseAsync(Lease lease);
    Task CommitGrantAsync(GrantCommitGroup group);
    Task<KernelStoreSnapshot> LoadAsync();
    Task<long> NextRouteSeqAsync();
    Task CommitRouteGroupAsync(RouteCommitGroup group);
    Task<long> GetCommitVersionAsync(int rmsId);
    Task<WriterGrant> AcquireWriterAsync(string writerInstanceId) => Task.FromResult(new WriterGrant(0, writerInstanceId, DateTime.UtcNow));
    Task<KernelOperationReceipt?> GetOperationAsync(Guid operationId) => Task.FromResult<KernelOperationReceipt?>(null);
}
