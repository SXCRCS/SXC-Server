using Kean.Application.Query.ViewModels;
using System;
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
        /// <summary>人工操作记录分页查询，按时间倒序；时间为 UTC，keyword 模糊匹配对象编号和参数（车号 / 格码 / 作业号）</summary>
        Task<(IEnumerable<KernelUserOpView> Items, int Total)> GetUserOpHistory(string opType, string state, string operatorId, string keyword,
            DateTime? fromUtc, DateTime? toUtc, int offset, int limit);
        /// <summary>避让热点：from ~ to（含当天，本地日期）按路段汇总，耽误最多的在前；只返回有退让、没处退或有建议的路段</summary>
        Task<IEnumerable<KernelEvasionView>> GetEvasionStats(string siteId, DateTime from, DateTime to);
    }
}
