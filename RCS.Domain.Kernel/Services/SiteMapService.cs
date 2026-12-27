#nullable enable
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.Services
{
    /// <summary>
    /// 场地地图服务（地图发布、加载、字典与实测坐标读取）
    /// 与原框架一致：构造注入 Domain 层仓储接口 ISiteMapRepository，由 Infrastructure.Repository.SiteMapRepository 实现；
    /// 在调用方命令（StartKernelCommand）的工作单元内执行，随命令一起提交 / 回滚
    /// </summary>
    public class SiteMapService(
        ISiteMapRepository repository,            // 场地地图仓库
        KernelOptions options,                    // Kernel 配置
        ILogger<SiteMapService> logger,
        IVehicleModelProvider? vehicleModels = null // 车型提供者（由 Domain.Device 注册）
    ) : ISiteMapService
    {
        private const int SchemaVersion = 1;

        /// <summary>
        /// 读业务库 → 转换 → 校验 → 与最近一次发布比哈希：相同沿用，不同 build_id / config_version 各加一并写入全部静态定义。
        /// 库里只留与当前 WCS_CELL 一致的这一份，旧地图都删掉
        /// </summary>
        public async Task<SitePublication> PublishAsync(SiteMapOptions opt, string createdBy)
        {
            var site = options.SiteId;
            var cells = await repository.GetActiveSourceCellsAsync().ConfigureAwait(false);
            var dicts = await repository.GetAllDictItemsAsync().ConfigureAwait(false);
            // 地图校验需要车型规则（方向码边 = 车型边）：车型由设备适配层经 IVehicleModelProvider 提供
            var model = (vehicleModels ?? throw new InvalidOperationException("未注册车型提供者 IVehicleModelProvider（由 Domain.Device 注册），无法校验并发布地图。")).CreateAdapter();
            var b = SiteMapBuilder.Build(cells, dicts, opt, model);

            var latest = await repository.GetLatestConfigForUpdateAsync(site).ConfigureAwait(false);
            if (latest != null && latest.ContentHash.AsSpan().SequenceEqual(b.Hash))
            {
                await repository.DeleteOtherBuildsAsync(site, latest.BuildId).ConfigureAwait(false);
                return new SitePublication(latest.BuildId, latest.ConfigVersion, b.Map with { BuildId = latest.BuildId },
                    new CellCodeIndex(b.Codes), true, b.Warnings);
            }

            long build = (latest?.BuildId ?? 0) + 1;
            long ver = (latest?.ConfigVersion ?? 0) + 1;
            var config = new SiteConfigModel
            {
                SiteId = site,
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
                PublishedAtUtc = DateTime.UtcNow,
                CreatedBy = createdBy ?? "",
            };

            foreach (var c in b.CellRows) { c.SiteId = site; c.BuildId = build; }

            var laneModels = new List<SiteLaneModel>(b.Lanes.Count);
            var laneCellModels = new List<SiteLaneCellModel>();
            foreach (var (lane, local) in b.Lanes)
            {
                laneModels.Add(new SiteLaneModel
                {
                    SiteId = site,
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
                        SiteId = site,
                        BuildId = build,
                        Layer = lane.Layer,
                        LaneId = lane.LaneId,
                        Seq = i,
                        CellIdx = local[i],
                    });
                }
            }

            foreach (var r in b.Resources) { r.SiteId = site; r.BuildId = build; }

            bool renumbered = latest != null && await RenumberedAsync(site, latest.BuildId, b.CellRows).ConfigureAwait(false);
            await repository.SavePublicationAsync(config, b.CellRows, laneModels, laneCellModels, b.Resources).ConfigureAwait(false);
            await repository.DeleteOtherBuildsAsync(site, build).ConfigureAwait(false);
            logger.LogInformation(DomainParameter.LogEventId, "地图已发布：build_id={BuildId} config_version={Version}", build, ver);
            return new SitePublication(build, ver, b.Map with { BuildId = build }, new CellCodeIndex(b.Codes), false, b.Warnings, renumbered);
        }

        /// <summary>旧地图上有格码的格，在新地图同一层、同一格号上是不是变了（格码不同或没有这个格）</summary>
        private async Task<bool> RenumberedAsync(string site, long oldBuild, IReadOnlyList<SiteCellModel> cells)
        {
            var now = cells.ToDictionary(c => (c.Layer, c.CellIdx), c => c.CellCode);
            return (await repository.GetCellsByBuildAsync(site, oldBuild).ConfigureAwait(false))
                .Any(c => c.CellCode.Length > 0 && now.GetValueOrDefault((c.Layer, c.CellIdx)) != c.CellCode);
        }

        /// <summary>
        /// 从已发布的静态定义重建地图、巷道、关键格、提升机与格码对照
        /// </summary>
        public async Task<SitePublication?> LoadAsync(long? buildId = null)
        {
            var site = options.SiteId;
            var sc = await repository.GetConfigAsync(site, buildId).ConfigureAwait(false);
            if (sc == null) return null;

            var cellRows = await repository.GetCellsByBuildAsync(site, sc.BuildId).ConfigureAwait(false);
            var laneRows = await repository.GetLanesByBuildAsync(site, sc.BuildId).ConfigureAwait(false);
            var laneCells = await repository.GetLaneCellsByBuildAsync(site, sc.BuildId).ConfigureAwait(false);
            var res = await repository.GetResourcesByBuildAsync(site, sc.BuildId).ConfigureAwait(false);
            return SiteMapBuilder.Reconstruct(sc, cellRows, laneRows, laneCells, res);
        }

        /// <summary>
        /// 读 WCS_CELL 的 x_seer / y_seer（毫米），键为格码
        /// </summary>
        public async Task<IReadOnlyDictionary<string, CellSeer>> LoadSeerAsync()
        {
            var rows = await repository.GetActiveSourceCellsAsync().ConfigureAwait(false);
            var d = new Dictionary<string, CellSeer>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rows)
            {
                if (r.CellCode == null) continue;
                d[r.CellCode.Trim()] = new CellSeer(r.XSeer ?? 0, r.YSeer ?? 0);   // 实测坐标为空按 0
            }
            return d;
        }

        /// <summary>
        /// 读 sys_dict_data 指定键的值（同键多条取第一条）
        /// </summary>
        public async Task<IReadOnlyDictionary<string, string>> LoadDictAsync(IEnumerable<string> codes)
        {
            var want = new HashSet<string>(codes.Where(c => !string.IsNullOrWhiteSpace(c)), StringComparer.Ordinal);
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            if (want.Count == 0) return d;
            foreach (var r in await repository.GetAllDictItemsAsync().ConfigureAwait(false))
            {
                if (r.Code != null && want.Contains(r.Code) && !d.ContainsKey(r.Code))
                    d[r.Code] = r.Value ?? "";
            }
            return d;
        }

        /// <summary>
        /// 读 T_DEVICE_MAIN 中的提升机设备
        /// </summary>
        public async Task<IReadOnlyList<KernelLiftDeviceModel>> LoadDevicesAsync(IReadOnlyCollection<string> ids) =>
            await repository.GetDevicesAsync(ids).ConfigureAwait(false);

        public async Task<IReadOnlyList<KernelLiftDeviceModel>> LoadLiftDevicesAsync() =>
            await repository.GetLiftDevicesAsync().ConfigureAwait(false);

        /// <summary>
        /// 读 WCS_CELL 中当前有货（cell_status == 1）的格码列表
        /// </summary>
        public async Task<IReadOnlyList<string>> LoadLoadedCellsAsync() =>
            await repository.GetLoadedCellCodesAsync().ConfigureAwait(false);
    }
}
