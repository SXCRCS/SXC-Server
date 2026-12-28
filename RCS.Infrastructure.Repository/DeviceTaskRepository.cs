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
    /// 设备任务仓库
    /// </summary>
    public class DeviceTaskRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<DeviceTaskRepository> logger
    ) : Domain.Kernel.Repositories.IDeviceTaskRepository
    {
        public async Task<int?> GetRouteStepLayerAsync(string siteId, string routeId, int step)
        {
            var row = await database.From<route_step>()
                .Where(s => s.site_id == siteId && s.route_id == routeId && s.step == step)
                .Single()
                .ConfigureAwait(false);
            return row?.layer;
        }

        public async Task<DeviceTaskModel> GetForUpdateAsync(long taskId)
        {
            var row = await database.From<device_task>()
                .Lock(Lock.Ulock)
                .Where(t => t.task_id == taskId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<DeviceTaskModel>(row.AsUtc());
        }

        public Task<long> NextWireCommandSeqAsync()
        {
            return database.NextSequenceAsync("device_task_seq");
        }

        public async Task<string> GetActiveJobIdAsync(string siteId, int rmsId)
        {
            var row = await database.From<kernel_job>()
                .Where(j => j.site_id == siteId && j.claimed_by == rmsId && j.active == true)
                .Single()
                .ConfigureAwait(false);
            return row?.job_id;
        }

        public async Task InsertAsync(DeviceTaskModel model)
        {
            logger.LogDebug("插入设备任务 {TaskId}", model.task_id);
            await database.From<device_task>()
                .Add(mapper.Map<device_task>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateAsync(DeviceTaskModel model)
        {
            await database.From<device_task>()
                .Update(
                    mapper.Map<device_task>(model),
                    nameof(device_task.site_id),
                    nameof(device_task.wire_command_id),
                    nameof(device_task.adapter_generation),
                    nameof(device_task.created_at_utc))
                .ConfigureAwait(false);
        }

        public async Task<List<DeviceTaskModel>> GetByVehicleAsync(string siteId, int rmsId)
        {
            var rows = await database.From<device_task>()
                .Where(t => t.site_id == siteId && t.rms_id == rmsId)
                .OrderBy(t => t.task_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<DeviceTaskModel>>(rows.AsUtc());
        }

        public async Task<List<DeviceTaskModel>> GetActiveAsync(string siteId)
        {
            var rows = await database.From<device_task>()
                .Where(t => t.site_id == siteId && t.active == true)
                .OrderBy(t => t.task_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<DeviceTaskModel>>(rows.AsUtc());
        }

        public async Task<List<DeviceTaskModel>> GetByJobAsync(string siteId, string jobId, int limit)
        {
            // 先实时表后历史表：两次读之间刚好被归档的行会读到两次，不会漏；按 task_id 去重
            // 先只从作业号索引取编号，再按主键读整行：边按索引边回主键，会和正在改这条指令的互相等（改是先主键后索引）
            var ids = (await database.From<device_task>()
                .Where(t => t.job_id == jobId)
                .OrderBy(t => t.task_id, Order.Descending)
                .Take(limit)
                .Select(t => new { t.task_id })
                .ConfigureAwait(false)).Select(t => t.task_id).ToArray();
            var live = ids.Length == 0 ? [] : await database.From<device_task>()
                .Where(t => ids.Contains(t.task_id) && t.site_id == siteId)
                .Select()
                .ConfigureAwait(false);
            var archived = await database.From<device_task_his>()
                .Where(t => t.site_id == siteId && t.job_id == jobId)
                .OrderBy(t => t.task_id, Order.Descending)
                .Take(limit)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<DeviceTaskModel>>(live.AsUtc())
                .Concat(mapper.Map<List<DeviceTaskModel>>(archived))
                .DistinctBy(t => t.task_id)
                .OrderByDescending(t => t.task_id)
                .Take(limit)
                .ToList();
        }

        public async Task ClearBySiteAsync(string siteId)
        {
            await database.From<device_task>()
                .Where(t => t.site_id == siteId)
                .Delete()
                .ConfigureAwait(false);
        }

        /// <summary>
        /// 内核只读写执行中的行（LoadActiveAsync / 按 task_id 更新），结束超过宽限期的行不会再被改，可以整行迁走。
        /// 历史表主键沿用 task_id，重复归档覆盖；事务由命令总线的工作单元提供。
        /// </summary>
        public async Task<int> ArchiveFinishedAsync(DateTime updatedBeforeUtc, int batch)
        {
            var rows = (await database.From<device_task>()
                .Where(t => t.active == false && t.updated_at_utc < updatedBeforeUtc)
                .OrderBy(t => t.task_id, Order.Ascending)
                .Take(batch)
                .Select()
                .ConfigureAwait(false)).ToList();
            if (rows.Count == 0) return 0;

            var ids = rows.Select(t => t.task_id).ToList();
            await database.From<device_task_his>().Where(h => ids.Contains(h.task_id)).Delete().ConfigureAwait(false);
            await database.From<device_task_his>().AddRange(mapper.Map<List<device_task_his>>(rows)).ConfigureAwait(false);
            await database.From<device_task>().Where(t => ids.Contains(t.task_id)).Delete().ConfigureAwait(false);
            logger.LogDebug("设备任务归档 {Count} 条（task_id {First}～{Last}）", rows.Count, ids[0], ids[^1]);
            return rows.Count;
        }
    }
}
