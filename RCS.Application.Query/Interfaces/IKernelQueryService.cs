using Kean.Application.Query.ViewModels;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces
{
    /// <summary>
    /// 调度内核只读查询服务（CQRS 读侧，与其它域查询服务保持一致架构）
    /// </summary>
    public interface IKernelQueryService
    {
        Task<KernelSiteRuntimeView> GetSiteRuntime(string siteId);
        Task<IEnumerable<KernelVehicleView>> GetVehicles(string siteId, int? rmsId = null);
        Task<KernelRouteView> GetCurrentRoute(string siteId, int rmsId);
        /// <summary>内核作业，按更新时间倒序；activeOnly 为 true 时只取未结束的（含待派车、待人工）</summary>
        Task<IEnumerable<KernelJobView>> GetJobs(string siteId, bool activeOnly = true, int? limit = 200);
        Task<IEnumerable<KernelAlarmView>> GetAlarms(string siteId, int? rmsId = null, int? limit = 100);
        Task<IEnumerable<KernelUserOpView>> GetUserOps(string siteId, int? limit = 100);
    }
}
