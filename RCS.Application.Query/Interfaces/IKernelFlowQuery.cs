using Kean.Domain.Kernel.TaskFlow;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

public interface IKernelFlowQuery
{
    Task<FlowPage> GetAsync(string site, int limit, CancellationToken stop);
}
