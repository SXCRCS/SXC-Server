using Kean.Application.Query.ViewModels;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces
{
    /// <summary>
    /// 四向车设备指令（dbo.device_task 实时表 + dbo.device_task_his 历史表）只读查询
    /// </summary>
    public interface IKernelDeviceTaskQuery
    {
        /// <summary>
        /// 按作业（经 route 关联）、路线或车号过滤，按创建时间倒序取最近若干条。
        /// 带作业或路线时实时表和历史表一起查；否则 history 为 false 只查实时表、为 true 只查历史表、为 null 两张表一起查。
        /// </summary>
        Task<IEnumerable<KernelDeviceTaskView>> GetAsync(string siteId, string jobId, string routeId, int? rmsId, bool? history, int limit);
    }
}
