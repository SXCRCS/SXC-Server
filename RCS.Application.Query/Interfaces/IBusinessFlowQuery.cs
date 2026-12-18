using System;
using System.Collections.Generic;
using Kean.Application.Query.ViewModels;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

public interface IBusinessFlowQuery
{
    /// <summary>最近若干张控制单的业务留痕（监控页需关注面板）。</summary>
    Task<BusinessFlowPage> GetRecentAsync(string site, TimeZoneInfo zone, int limit, CancellationToken stop);

    /// <summary>按控制单号（IO_CONTROL / IO_CONTROL_HIS）批量读取业务留痕（业务单据页当前页）。</summary>
    Task<BusinessFlowPage> GetSelectedAsync(string site, TimeZoneInfo zone, IReadOnlyCollection<int> controlIds, CancellationToken stop);
}
