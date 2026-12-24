using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>人工操作记录端口</summary>
public interface IKernelUserOpLog
{
    Task AppendAsync(KernelUserOp op);
}
