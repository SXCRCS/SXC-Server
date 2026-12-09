#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain;
using Kean.Domain.Shared;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.DependencyInjection;

namespace Kean.Infrastructure.Repository.Kernel;

/// <summary>
/// 场地地图领域服务实现（ISiteMapService）：
/// 通过 Seedwork 后台工作单元（IBackgroundWorkUnit → CommandBus） 在单次工作单元内调度 ISiteMapRepository 完成发布、加载与字典/实测坐标读取。
/// </summary>
public sealed class SiteMapService(IBackgroundWorkUnit uow, KernelOptions options, IVehicleModelProvider? vehicleModels = null) : ISiteMapService
{
    private readonly string _site = options.SiteId;
    private const int SchemaVersion = 1;

    /// <summary>读业务库 → 转换 → 校验 → 与最近一次发布比哈希：相同沿用，不同 build_id / config_version 各加一并写入全部静态定义</summary>
    public Task<SitePublication> PublishAsync(SiteMapOptions opt, string createdBy) =>
        uow.Execute(async sp =>
        {
            var repo = sp.GetRequiredService<ISiteMapRepository>();
            var cells = await repo.GetActiveSourceCellsAsync().ConfigureAwait(false);
            var dicts = await repo.GetAllDictItemsAsync().ConfigureAwait(false);
            // 地图校验需要车型规则（方向码边 = 车型边）：车型由设备适配层经 IVehicleModelProvider 提供
            var model = (vehicleModels ?? throw new InvalidOperationException("未注册车型提供者 IVehicleModelProvider（由 Domain.Device 注册），无法校验并发布地图。")).CreateAdapter();
            var b = SiteMapBuilder.Build(cells, dicts, opt, model);

            var latest = await repo.GetLatestConfigForUpdateAsync(_site).ConfigureAwait(false);
            if (latest != null && latest.ContentHash.AsSpan().SequenceEqual(b.Hash))
                return new SitePublication(latest.BuildId, latest.ConfigVersion, b.Map with { BuildId = latest.BuildId },
                    new CellCodeIndex(b.Codes), true, b.Warnings);

            long build = (latest?.BuildId ?? 0) + 1;
            long ver = (latest?.ConfigVersion ?? 0) + 1;
            var now = DateTime.UtcNow;

            var config = new SiteConfigModel
            {
                SiteId = _site,
                ConfigVersion = ver,
                BuildId = build,
                SchemaVersion = SchemaVersion,
                Width = b.Map.Width,
                Height = b.Map.Height,
                TickMs = (decimal)b.Map.TickMs,
                KernelParamsJson = "{}",
                EvasionParamsJson = "{}",
                LayersJson = b.LayersJson,
                SiteRulesJson = b.RulesJson,
                ContentHash = b.Hash,
                PublishedAtUtc = now,
                CreatedBy = createdBy ?? "",
            };

            foreach (var c in b.CellRows) { c.SiteId = _site; c.BuildId = build; }

            var laneModels = new List<SiteLaneModel>(b.Lanes.Count);
            var laneCellModels = new List<SiteLaneCellModel>();
            foreach (var (lane, local) in b.Lanes)
            {
                laneModels.Add(new SiteLaneModel
                {
                    SiteId = _site,
                    BuildId = build,
                    Layer = lane.Layer,
                    LaneId = lane.LaneId,
                    Axis = (byte)lane.Axis,
                    AllowedDirections = (byte)lane.AllowedDirections,
                    DeadEnd = lane.DeadEnd,
                });
                for (int i = 0; i < local.Count; i++)
                {
                    laneCellModels.Add(new SiteLaneCellModel
                    {
                        SiteId = _site,
                        BuildId = build,
                        Layer = lane.Layer,
                        LaneId = lane.LaneId,
                        Seq = i,
                        CellIdx = local[i],
                    });
                }
            }

            foreach (var r in b.Resources) { r.SiteId = _site; r.BuildId = build; }

            await repo.SavePublicationAsync(config, b.CellRows, laneModels, laneCellModels, b.Resources).ConfigureAwait(false);
            return new SitePublication(build, ver, b.Map with { BuildId = build }, new CellCodeIndex(b.Codes), false, b.Warnings);
        });

    /// <summary>从已发布的静态定义重建地图、巷道、关键格、提升机与格码对照</summary>
    public Task<SitePublication?> LoadAsync(long? buildId = null) =>
        uow.Execute<SitePublication?>(async sp =>
        {
            var repo = sp.GetRequiredService<ISiteMapRepository>();
            var sc = await repo.GetConfigAsync(_site, buildId).ConfigureAwait(false);
            if (sc == null) return null;

            var cellRows = await repo.GetCellsByBuildAsync(_site, sc.BuildId).ConfigureAwait(false);
            var laneRows = await repo.GetLanesByBuildAsync(_site, sc.BuildId).ConfigureAwait(false);
            var laneCells = await repo.GetLaneCellsByBuildAsync(_site, sc.BuildId).ConfigureAwait(false);
            var res = await repo.GetResourcesByBuildAsync(_site, sc.BuildId).ConfigureAwait(false);

            return SiteMapBuilder.Reconstruct(sc, cellRows, laneRows, laneCells, res);
        });

    /// <summary>读 WCS_CELL 的 x_seer / y_seer（毫米），键为格码</summary>
    public Task<IReadOnlyDictionary<string, CellSeer>> LoadSeerAsync() =>
        uow.Execute<IReadOnlyDictionary<string, CellSeer>>(async sp =>
        {
            var repo = sp.GetRequiredService<ISiteMapRepository>();
            var rows = await repo.GetActiveSourceCellsAsync().ConfigureAwait(false);
            var d = new Dictionary<string, CellSeer>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                if (r.CellCode == null) continue;
                d[r.CellCode.Trim()] = new CellSeer(r.XSeer ?? 0, r.YSeer ?? 0);   // shk：实测坐标为空按 0，与旧实现一致【内核集成开发规格§1】
            }
            return d;
        });

    /// <summary>读 sys_dict_data 指定键的值（同键多条取第一条）</summary>
    public Task<IReadOnlyDictionary<string, string>> LoadDictAsync(IEnumerable<string> codes)
    {
        var want = new HashSet<string>(codes.Where(c => !string.IsNullOrWhiteSpace(c)), StringComparer.Ordinal);
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (want.Count == 0) return Task.FromResult<IReadOnlyDictionary<string, string>>(d);
        return uow.Execute<IReadOnlyDictionary<string, string>>(async sp =>
        {
            var repo = sp.GetRequiredService<ISiteMapRepository>();
            var rows = await repo.GetAllDictItemsAsync().ConfigureAwait(false);
            foreach (var r in rows)
            {
                if (r.Code != null && want.Contains(r.Code) && !d.ContainsKey(r.Code))
                    d[r.Code] = r.Value ?? "";
            }
            return d;
        });
    }
}
