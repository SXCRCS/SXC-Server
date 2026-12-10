using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>人工操作记录端口</summary>
public interface IKernelUserOpLog
{
    Task AppendAsync(KernelUserOp op);
}
