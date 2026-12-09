#nullable enable
using AutoMapper;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// 场地地图持久化仓储（仅负责纯数据读写与模型映射）
    /// </summary>
    public sealed class SiteMapRepository(IMapper mapper, IDefaultDb database, KernelOptions options) : ISiteMapRepository
    {
        private readonly int _timeoutSec = Math.Max(30, (options.StoreTimeoutMs + 999) / 1000);

        private IDefaultDb Db()
        {
            database.CommandTimeout = _timeoutSec;
            return database;
        }

        public async Task<List<KernelWcsCellModel>> GetActiveSourceCellsAsync()
        {
            // shk：删除过滤下推到 SQL，等价旧 ISNULL(is_delete, 0) = 0；作用逻辑：用可空只读实体读 WCS_CELL，保留 f_z / cell_type / x_seer 等的 NULL【内核集成开发规格§1】
            var rows = await Db().From<KernelWcsCellSource>(nameof(WCS_CELL))
                .Where(c => c.is_delete == null || c.is_delete == false)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<KernelWcsCellModel>>(rows.ToList());
        }

        public async Task<List<KernelDictModel>> GetAllDictItemsAsync()
        {
            var rows = await Db().From<sys_dict_data>().Select().ConfigureAwait(false);
            return mapper.Map<List<KernelDictModel>>(rows);
        }

        public async Task<SiteConfigModel?> GetLatestConfigForUpdateAsync(string siteId)
        {
            var row = await Db().From<site_config>()
                .Lock(Lock.UHoldLock)
                .Where(c => c.site_id == siteId)
                .OrderBy(c => c.config_version, Order.Descending)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<SiteConfigModel?>(row);
        }

        public async Task<SiteConfigModel?> GetConfigAsync(string siteId, long? buildId = null)
        {
            var query = Db().From<site_config>();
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
            var db = Db();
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
        }

        public async Task<List<SiteCellModel>> GetCellsByBuildAsync(string siteId, long buildId)
        {
            var rows = await Db().From<cell>()
                .Where(c => c.site_id == siteId && c.build_id == buildId)
                .OrderBy(c => c.layer, Order.Ascending)
                .OrderBy(c => c.cell_idx, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<SiteCellModel>>(rows);
        }

        public async Task<List<SiteLaneModel>> GetLanesByBuildAsync(string siteId, long buildId)
        {
            var rows = await Db().From<lane>()
                .Where(l => l.site_id == siteId && l.build_id == buildId)
                .OrderBy(l => l.lane_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<SiteLaneModel>>(rows);
        }

        public async Task<List<SiteLaneCellModel>> GetLaneCellsByBuildAsync(string siteId, long buildId)
        {
            var rows = await Db().From<lane_cell>()
                .Where(lc => lc.site_id == siteId && lc.build_id == buildId)
                .OrderBy(lc => lc.lane_id, Order.Ascending)
                .OrderBy(lc => lc.seq, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<SiteLaneCellModel>>(rows);
        }

        public async Task<List<SiteResourceModel>> GetResourcesByBuildAsync(string siteId, long buildId)
        {
            var rows = await Db().From<resource_definition>()
                .Where(r => r.site_id == siteId && r.build_id == buildId)
                .OrderBy(r => r.resource_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<SiteResourceModel>>(rows);
        }
    }
}
