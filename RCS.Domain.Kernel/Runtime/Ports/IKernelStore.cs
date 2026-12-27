using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>
/// 调度内核运行期持久化端口（由 PersistentKernelStore 或 InMemoryKernelStore 实现）。
/// 写不能卡住调用的线程：真库的放到线程池，返回后还没写完；内存库当场写完，内核就当场算写成
/// </summary>
public interface IKernelStore
{
    /// <summary>写一台车的全部东西，一个事务。库里的快照版本已经够新就算写成。同一台车同时只有一次写</summary>
    Task SaveVehicleAsync(VehicleWrite write);
    /// <summary>写一条不属于哪台车的租约：隔离格、停用设施、无主租约的释放</summary>
    Task SaveLeaseAsync(Lease lease);
    Task<KernelStoreSnapshot> LoadAsync();
    /// <summary>取一段路线序号（只增不减，重启也不回退）</summary>
    Task<(long First, int Count)> TakeRouteSeqAsync();
    Task<WriterGrant> AcquireWriterAsync(string writerInstanceId) => Task.FromResult(new WriterGrant(0, writerInstanceId, DateTime.UtcNow));
    /// <summary>写认领关闭 fence（已存在视为成功，幂等）</summary>
    Task SaveClaimFenceAsync(ClaimFenceRecord fence);
}
