using Kean.Application.Query.ViewModels;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces
{
    /// <summary>
    /// 四向车物理动作帧（dbo.device_task）只读查询
    /// </summary>
    public interface IKernelDeviceTaskQuery
    {
        /// <summary>按作业（经 route 关联）、路线或车号过滤，按创建时间倒序取最近若干帧。</summary>
        Task<IEnumerable<KernelDeviceTaskView>> GetAsync(string siteId, string jobId, string routeId, int? rmsId, int limit);
    }
}
