#nullable enable
using AutoMapper;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 场地地图仓库
    /// </summary>
    public class SiteMapRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<SiteMapRepository> logger
    ) : Domain.Kernel.Repositories.ISiteMapRepository
    {
        public async Task<List<KernelWcsCellModel>> GetActiveSourceCellsAsync()
        {
            // P0-0：WCS_CELL.is_delete 是出库站台/输送线逻辑有货标志而非软删除，禁用格仅由 SiteMapBuilder 按 cell_type == -1 判定，不再按 is_delete 过滤
            var rows = await database.From<KernelWcsCellSource>(nameof(WCS_CELL))
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<KernelWcsCellModel>>(rows.ToList());
        }

        public async Task<List<string>> GetLoadedCellCodesAsync()
        {
            int loaded = 1;
            var rows = await database.From<KernelWcsCellSource>(nameof(WCS_CELL))
                .Where(c => c.cell_status == loaded)
                .Select()
                .ConfigureAwait(false);
            return rows
                .Select(r => r.cell_code?.Trim())
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()!;
        }

        public async Task<List<KernelDictModel>> GetAllDictItemsAsync()
        {
            var rows = await database.From<sys_dict_data>().Select().ConfigureAwait(false);
            return mapper.Map<List<KernelDictModel>>(rows);
        }

        public async Task<List<KernelLiftDeviceModel>> GetLiftDevicesAsync()
        {
            string elevator = nameof(Domain.Device.Enums.DeviceType.Elevator);
            var rows = await database.From<T_DEVICE_MAIN>()
                .Where(d => d.DEVICE_TYPE == elevator)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<KernelLiftDeviceModel>>(rows);
        }

        public async Task<List<KernelLiftDeviceModel>> GetDevicesAsync(IReadOnlyCollection<string> ids)
        {
            var set = new HashSet<string>(ids ?? []);
            var rows = await database.From<T_DEVICE_MAIN>().Select().ConfigureAwait(false);
            return mapper.Map<List<KernelLiftDeviceModel>>(rows.Where(d => set.Contains(d.DEVICE_ID?.Trim())));
        }

        public async Task<SiteConfigModel?> GetLatestConfigForUpdateAsync(string siteId)
        {
            var row = await database.From<site_config>()
                .Lock(Lock.UHoldLock)
                .Where(c => c.site_id == siteId)
                .OrderBy(c => c.config_version, Order.Descending)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<SiteConfigModel?>(row);
        }

        public async Task<SiteConfigModel?> GetConfigAsync(string siteId, long? buildId = null)
        {
            var query = database.From<site_config>();
            if (buildId.HasValue)
            {
                long b = buildId.Value;
                query = query.Where(c => c.site_id == siteId && c.build_id == b);
            }
            else
            {
                query = query.Where(c => c.site_id == siteId);
            }

            var row = await query
                .OrderBy(c => c.config_version, Order.Descending)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<SiteConfigModel?>(row);
        }

        public async Task SavePublicationAsync(
            SiteConfigModel config,
            IReadOnlyList<SiteCellModel> cells,
            IReadOnlyList<SiteLaneModel> lanes,
            IReadOnlyList<SiteLaneCellModel> laneCells,
            IReadOnlyList<SiteResourceModel> resources)
        {
            var db = database;
            await db.From<site_config>().Add(mapper.Map<site_config>(config)).ConfigureAwait(false);
            if (cells.Count > 0)
            {
                await db.From<cell>().AddRange(mapper.Map<List<cell>>(cells)).ConfigureAwait(false);
            }
            if (lanes.Count > 0)
            {
                await db.From<lane>().AddRange(mapper.Map<List<lane>>(lanes)).ConfigureAwait(false);
            }
            if (laneCells.Count > 0)
            {
                await db.From<lane_cell>().AddRange(mapper.Map<List<lane_cell>>(laneCells)).ConfigureAwait(false);
            }
            if (resources.Count > 0)
            {
                await db.From<resource_definition>().AddRange(mapper.Map<List<resource_definition>>(resources)).ConfigureAwait(false);
            }
            logger.LogDebug("地图发布写入：site={SiteId} build={BuildId} 格 {Cells} 巷道 {Lanes} 资源 {Resources}", config.SiteId, config.BuildId, cells.Count, lanes.Count, resources.Count);
        }

        public async Task DeleteOtherBuildsAsync(string siteId, long keepBuildId)
        {
            await database.From<resource_definition>().Where(r => r.site_id == siteId && r.build_id != keepBuildId).Delete().ConfigureAwait(false);
            await database.From<lane_cell>().Where(l => l.site_id == siteId && l.build_id != keepBuildId).Delete().ConfigureAwait(false);
            await database.From<lane>().Where(l => l.site_id == siteId && l.build_id != keepBuildId).Delete().ConfigureAwait(false);
            await database.From<cell>().Where(c => c.site_id == siteId && c.build_id != keepBuildId).Delete().ConfigureAwait(false);
            int builds = await database.From<site_config>().Where(c => c.site_id == siteId && c.build_id != keepBuildId).Delete().ConfigureAwait(false);
            if (builds > 0) logger.LogInformation("旧地图已删除 {Count} 份，只留 build={BuildId}", builds, keepBuildId);
        }

        public async Task<List<SiteCellModel>> GetCellsByBuildAsync(string siteId, long buildId)
        {
            var rows = await database.From<cell>()
                .Where(c => c.site_id == siteId && c.build_id == buildId)
                .OrderBy(c => c.layer, Order.Ascending)
                .OrderBy(c => c.cell_idx, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<SiteCellModel>>(rows);
        }

        public async Task<List<SiteLaneModel>> GetLanesByBuildAsync(string siteId, long buildId)
        {
            var rows = await database.From<lane>()
                .Where(l => l.site_id == siteId && l.build_id == buildId)
                .OrderBy(l => l.lane_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<SiteLaneModel>>(rows);
        }

        public async Task<List<SiteLaneCellModel>> GetLaneCellsByBuildAsync(string siteId, long buildId)
        {
            var rows = await database.From<lane_cell>()
                .Where(lc => lc.site_id == siteId && lc.build_id == buildId)
                .OrderBy(lc => lc.lane_id, Order.Ascending)
                .OrderBy(lc => lc.seq, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<SiteLaneCellModel>>(rows);
        }

        public async Task<List<SiteResourceModel>> GetResourcesByBuildAsync(string siteId, long buildId)
        {
            var rows = await database.From<resource_definition>()
                .Where(r => r.site_id == siteId && r.build_id == buildId)
                .OrderBy(r => r.resource_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<SiteResourceModel>>(rows);
        }
    }
}
