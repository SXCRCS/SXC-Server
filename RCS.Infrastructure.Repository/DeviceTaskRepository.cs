using AutoMapper;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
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

        public async Task ClearBySiteAsync(string siteId)
        {
            await database.From<device_task>()
                .Where(t => t.site_id == siteId)
                .Delete()
                .ConfigureAwait(false);
        }
    }
}
