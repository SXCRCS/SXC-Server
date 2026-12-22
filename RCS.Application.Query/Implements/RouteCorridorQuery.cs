#nullable enable
using Kean.Application.Query.Interfaces;
using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements;

/// <summary>只读查询固定设备出入库通路状态（NoLock 读 T_DEVICE_MAIN 与 T_DEVICE_ROUTE）</summary>
public sealed class RouteCorridorQuery(IDefaultDb database) : IRouteCorridorQuery
{
    public async Task<RouteCorridorSnapshot> GetAsync(string site, CancellationToken stop)
    {
        var devicesTask = database.From<T_DEVICE_MAIN>().Lock(Infrastructure.Database.Lock.NoLock).Select();
        var routesTask = database.From<T_DEVICE_ROUTE>().Lock(Infrastructure.Database.Lock.NoLock).Select();
        await Task.WhenAll(devicesTask, routesTask).ConfigureAwait(false);
        stop.ThrowIfCancellationRequested();

        var devices = (await devicesTask.ConfigureAwait(false))
            .Select(d => new CorridorDeviceInput(
                d.DEVICE_ID,
                d.DEVICE_TYPE,
                d.DEVICE_DRIVER,
                d.DEVICE_PARAMS,
                d.DEVICE_STATUS,
                d.DEVICE_ERROR,
                d.DEVICE_FLAG))
            .ToArray();

        var routes = (await routesTask.ConfigureAwait(false))
            .Select(r => new CorridorRouteInput(
                r.ROUTE_ID,
                r.ROUTE_START,
                r.ROUTE_END,
                r.ROUTE_FLAG,
                r.ROUTE_STATUS,
                r.ROUTE_WEIGHT,
                r.FLAG_CHANGED_AT,
                r.FLAG_CHANGE_SOURCE,
                r.FLAG_CHANGED_BY,
                r.FLAG_CHANGE_DEVICE,
                r.HEALTH_CHANGED_AT,
                r.HEALTH_CHANGE_DEVICE,
                r.HEALTH_CHANGE_STATE,
                r.HEALTH_CHANGE_ERROR))
            .ToArray();

        return RouteCorridorEvaluator.Evaluate(devices, routes, DateTimeOffset.UtcNow);
    }
}
