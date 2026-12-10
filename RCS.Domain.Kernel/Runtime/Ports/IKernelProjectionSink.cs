using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>投影输出端口</summary>
public interface IKernelProjectionSink
{
    Task<ProjectionWriteResult> WriteAsync(ProjectionBatch batch);
}
