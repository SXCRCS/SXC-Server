#nullable enable
using Kean.Application.Query.ViewModels;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

/// <summary>固定设备出入库通路只读查询（不影响派单与拆分逻辑）</summary>
public interface IRouteCorridorQuery
{
    Task<RouteCorridorSnapshot> GetAsync(string site, CancellationToken stop);
}
