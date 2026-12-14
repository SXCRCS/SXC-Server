using System;
using Kean.Application.Query.ViewModels;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

public interface IBusinessFlowQuery
{
    Task<BusinessFlowPage> GetAsync(string site, TimeZoneInfo zone, int limit, CancellationToken stop);
}
