namespace Kean.Domain.Kernel.Repositories;

/// <summary>内核人工操作记录持久化仓储接口（对应 wcs_user_op）</summary>
public interface IKernelUserOpRepository
{
    Task<bool> ExistsAsync(string siteId, Guid operationId);
    Task InsertAsync(KernelUserOpRowModel model);
}
