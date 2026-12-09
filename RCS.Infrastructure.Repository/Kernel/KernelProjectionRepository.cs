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
    /// shk：内核投影输出仓储（IKernelProjectionRepository，线 E-4）：Scoped 仓储，基于 IDefaultDb + AutoMapper；
    /// shk：① 更新 rms_vehicles 8 列；② 按需更新 WCS_CELL.run_status_rms 锁格；③ 按需整体替换 vehicle_occupancy（source='exec'）【迁移方案§2.3.12 E-4】
    /// </summary>
    public sealed class KernelProjectionRepository : IKernelProjectionRepository
    {
        private readonly IMapper _mapper;
        private readonly IDefaultDb _database;

        public KernelProjectionRepository(IMapper mapper, IDefaultDb database, KernelOptions options)
        {
            _mapper = mapper;
            _database = database;
            _database.CommandTimeout = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);
        }

        /// <summary>保存一批车辆投影到 rms_vehicles、WCS_CELL 与 vehicle_occupancy</summary>
        public async Task<ProjectionWriteResult> SaveProjectionBatchAsync(
            ProjectionBatch batch,
            IReadOnlyList<VehicleOccupancyRowModel> occupancyRows)
        {
            var missing = new List<int>();
            int conflicts = 0;

            var codes = batch.Vehicles
                .Select(v => v.CellCode)
                .Where(c => !string.IsNullOrEmpty(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var realCellByCode = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (codes.Count > 0)
            {
                var cellRows = await _database.From<WCS_CELL>()
                    .Where(c => codes.Contains(c.cell_code))
                    .Select()
                    .ConfigureAwait(false);
                foreach (var c in cellRows)
                {
                    if (!string.IsNullOrEmpty(c.cell_code) && c.cell_code_rms != null && !realCellByCode.ContainsKey(c.cell_code))
                    {
                        realCellByCode[c.cell_code] = c.cell_code_rms;
                    }
                }
            }

            var localNow = DateTime.Now;
            foreach (var v in batch.Vehicles)
            {
                int rms = v.RmsId;
                var existing = await _database.From<rms_vehicles>()
                    .Where(r => r.rms_id == rms)
                    .Single()
                    .ConfigureAwait(false);
                if (existing == null)
                {
                    missing.Add(rms);
                    continue;
                }

                string realCell = existing.real_cell;
                if (!string.IsNullOrEmpty(v.CellCode) && realCellByCode.TryGetValue(v.CellCode, out var mappedRealCell))
                {
                    realCell = mappedRealCell;
                }

                string currentCell = v.CellCode;
                int layer = v.Layer;
                int battery = v.Battery ?? existing.battey;
                int charging = v.Charging ? 1 : 0;
                int status = v.RmsStatus;
                int taskNo = v.TaskNo;
                int hand = v.HandStatus;

                await _database.From<rms_vehicles>()
                    .Where(r => r.rms_id == rms)
                    .Update(new
                    {
                        current_cell = currentCell,
                        real_cell = realCell,
                        current_layer = layer,
                        battey = battery,
                        batteing = charging,
                        rms_status = status,
                        task_no = taskNo,
                        hand_status = hand,
                        update_time = localNow
                    })
                    .ConfigureAwait(false);
            }

            if (batch.WriteCellLocks)
            {
                // 先清后锁：同一批里 A 车离开、B 车进入的格不会被 A 的旧锁挡住
                foreach (var v in batch.Vehicles)
                {
                    int rms = v.RmsId;
                    var lockedRows = await _database.From<WCS_CELL>()
                        .Lock(Lock.Ulock)
                        .Where(c => c.run_status_rms == rms)
                        .Select()
                        .ConfigureAwait(false);

                    var keep = v.OccupiedCodes.Count > 0
                        ? new HashSet<string>(v.OccupiedCodes, StringComparer.OrdinalIgnoreCase)
                        : null;

                    foreach (var row in lockedRows)
                    {
                        if (keep != null && row.cell_code != null && keep.Contains(row.cell_code))
                        {
                            continue;
                        }

                        long cellId = row.cell_Id;
                        string guid = Guid.NewGuid().ToString("N");
                        await _database.From<WCS_CELL>()
                            .Where(c => c.cell_Id == cellId && c.run_status_rms == rms)
                            .Update(new { run_status_rms = 0, GuidNew = guid })
                            .ConfigureAwait(false);
                    }
                }

                foreach (var v in batch.Vehicles)
                {
                    if (v.OccupiedCodes.Count == 0) continue;
                    int rms = v.RmsId;
                    var occCodes = v.OccupiedCodes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (occCodes.Count == 0) continue;

                    var targetRows = await _database.From<WCS_CELL>()
                        .Lock(Lock.Ulock)
                        .Where(c => occCodes.Contains(c.cell_code))
                        .Select()
                        .ConfigureAwait(false);

                    foreach (var row in targetRows)
                    {
                        if (row.run_status_rms == 0)
                        {
                            long cellId = row.cell_Id;
                            string guid = Guid.NewGuid().ToString("N");
                            await _database.From<WCS_CELL>()
                                .Where(c => c.cell_Id == cellId && c.run_status_rms == 0)
                                .Update(new { run_status_rms = rms, GuidNew = guid })
                                .ConfigureAwait(false);
                        }
                        else if (row.run_status_rms != rms)
                        {
                            conflicts++;
                        }
                    }
                }
            }

            if (batch.WriteOccupancy)
            {
                string siteId = batch.SiteId;
                foreach (var v in batch.Vehicles)
                {
                    int rms = v.RmsId;
                    await _database.From<vehicle_occupancy>()
                        .Where(o => o.site_id == siteId && o.owner_rms == rms && o.source == "exec")
                        .Delete()
                        .ConfigureAwait(false);

                    var rows = occupancyRows.Where(r => r.OwnerRms == rms).ToList();
                    if (rows.Count == 0) continue;

                    var entities = _mapper.Map<List<vehicle_occupancy>>(rows);
                    await _database.From<vehicle_occupancy>()
                        .AddRange(entities)
                        .ConfigureAwait(false);
                }
            }

            return new ProjectionWriteResult(missing, conflicts);
        }
    }
}
