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
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// 设备任务持久化仓储（对应 device_task）
    /// </summary>
    public sealed class DeviceTaskRepository(IMapper mapper, IDefaultDb database, KernelOptions options) : IDeviceTaskRepository
    {
        private readonly int _timeoutSec = Math.Max(1, (options.StoreTimeoutMs + 999) / 1000);

        private IDefaultDb Db()
        {
            database.CommandTimeout = _timeoutSec;
            return database;
        }

        public async Task<int?> GetRouteStepLayerAsync(string siteId, string routeId, int step)
        {
            var row = await Db().From<route_step>()
                .Where(s => s.site_id == siteId && s.route_id == routeId && s.step == step)
                .Single()
                .ConfigureAwait(false);
            return row?.layer;
        }

        public async Task<DeviceTaskRowModel?> GetForUpdateAsync(long taskId)
        {
            var row = await Db().From<device_task>()
                .Lock(Lock.Ulock)
                .Where(t => t.task_id == taskId)
                .Single()
                .ConfigureAwait(false);
            return mapper.Map<DeviceTaskRowModel?>(row);
        }

        public Task<long> NextWireCommandSeqAsync()
        {
            return Db().NextSequenceAsync("device_task_seq");
        }

        public async Task InsertAsync(DeviceTaskRowModel model)
        {
            await Db().From<device_task>()
                .Add(mapper.Map<device_task>(model))
                .ConfigureAwait(false);
        }

        public async Task UpdateAsync(DeviceTaskRowModel model)
        {
            await Db().From<device_task>()
                .Update(
                    mapper.Map<device_task>(model),
                    nameof(device_task.site_id),
                    nameof(device_task.wire_command_id),
                    nameof(device_task.adapter_generation),
                    nameof(device_task.created_at_utc))
                .ConfigureAwait(false);
        }

        public async Task<List<DeviceTaskRowModel>> GetByVehicleAsync(string siteId, int rmsId)
        {
            var rows = await Db().From<device_task>()
                .Where(t => t.site_id == siteId && t.rms_id == rmsId)
                .OrderBy(t => t.task_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<DeviceTaskRowModel>>(rows);
        }

        public async Task<List<DeviceTaskRowModel>> GetActiveAsync(string siteId)
        {
            var rows = await Db().From<device_task>()
                .Where(t => t.site_id == siteId && t.active == true)
                .OrderBy(t => t.task_id, Order.Ascending)
                .Select()
                .ConfigureAwait(false);
            return mapper.Map<List<DeviceTaskRowModel>>(rows);
        }

        public async Task ClearBySiteAsync(string siteId)
        {
            await Db().From<device_task>()
                .Where(t => t.site_id == siteId)
                .Delete()
                .ConfigureAwait(false);
        }
    }
}
