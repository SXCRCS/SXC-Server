using Kean.Domain.Kernel.Models;
namespace Kean.Domain.Kernel.Runtime;

/// <summary>投影输出端口</summary>
public interface IKernelProjectionSink
{
    Task<ProjectionWriteResult> WriteAsync(ProjectionBatch batch);
}
