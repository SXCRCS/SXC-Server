using AutoMapper;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 设备仓库
    /// </summary>
    public class DeviceRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<DeviceRepository> logger
    ) : Domain.Device.Repositories.IDeviceRepository
    {
        private static readonly ConcurrentDictionary<string, bool> _broken = new(); // 配坏了、已经记过日志的设备

        /// <summary>
        /// 逐台转换：一台配坏了（参数、实时数据不是合法 JSON 等）只跳过它，不连累别的设备；同一台只记一次日志
        /// </summary>
        private List<Device> ToDevices(IEnumerable<T_DEVICE_MAIN> rows)
        {
            var devices = new List<Device>();
            foreach (var row in rows)
            {
                try
                {
                    devices.Add(mapper.Map<Device>(row));
                }
                catch (AutoMapperMappingException ex)
                {
                    if (_broken.TryAdd(row.DEVICE_ID, true))
                    {
                        logger.LogError(new EventId(1), ex, "设备【{Device}】的配置读不出来，跳过它：{Reason}（请核对 T_DEVICE_MAIN 这一行，改好后重启后端）。", row.DEVICE_ID, ex.GetBaseException().Message);
                    }
                }
            }
            return devices;
        }

        /*
         * 输送线设备。四向车也在 T_DEVICE_MAIN，但由调度内核管理：这里一律排除，
         * 否则启停、路径、首次状态推送都会把车当成输送线设备处理
         */
        private ISchema<T_DEVICE_MAIN> Devices()
        {
            var vehicle = nameof(DeviceType.FourWayVehicle);
            return database.From<T_DEVICE_MAIN>().Where(d => d.DEVICE_TYPE != vehicle);
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevices 方法
         */
        public async Task<IEnumerable<Device>> GetDevices()
        {
            return ToDevices(await Devices().Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevices 方法
         */
        public async Task<IEnumerable<Device>> GetDevices(bool enabled)
        {
            return ToDevices(await Devices()
                .Where(d => d.DEVICE_FLAG == enabled)
                .Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevices 方法
         */
        public async Task<IEnumerable<Device>> GetDevices(DeviceType type)
        {
            var deviceType = type.ToString();
            return ToDevices(await Devices()
                .Where(d => d.DEVICE_TYPE == deviceType)
                .Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevices 方法
         */
        public async Task<IEnumerable<Device>> GetDevices(params DeviceState[] state)
        {
            var range = state.Select(s => s.ToString());
            return ToDevices(await Devices()
                .Where(d => range.Contains(d.DEVICE_STATUS))
                .Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevice 方法
         * 取出当前输送机的设备信息
         */
        public async Task<Device> GetDevice(string id)
        {
            return mapper.Map<Device>(await Devices()
                .Where(d => d.DEVICE_ID == id)
                .Single());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.LockDevice 方法
         */
        public async Task LockDevice(string id, params int[] instruction)
        {
            string locked = (await database.From<T_DEVICE_MAIN>()
                .Lock(Lock.Ulock)   // 读出来算好再写回去：先占住这一行，别人同时改的不会被盖掉
                .Where(d => d.DEVICE_ID == id)
                .Single(d => new { d.DEVICE_LOCK }))
                .DEVICE_LOCK;
            await database.From<T_DEVICE_MAIN>()
                .Where(d => d.DEVICE_ID == id)
                .Update(new
                {
                    DEVICE_LOCK = string.Join(',', locked == string.Empty ? instruction : Array.ConvertAll(locked.Split(','), int.Parse).Union(instruction)),
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.UnlockDevice 方法
         */
        public async Task UnlockDevice(string id, params int[] instruction)
        {
            string locked = (await database.From<T_DEVICE_MAIN>()
                .Lock(Lock.Ulock)   // 读出来算好再写回去：先占住这一行，别人同时改的不会被盖掉
                .Where(d => d.DEVICE_ID == id)
                .Single(d => new { d.DEVICE_LOCK }))
                .DEVICE_LOCK;

            if (locked != string.Empty)
            {
                await database.From<T_DEVICE_MAIN>()
                    .Where(d => d.DEVICE_ID == id)
                    .Update(new
                    {
                        DEVICE_LOCK = string.Join(',', Array.ConvertAll(locked.Split(','), int.Parse).Except(instruction)),
                        UPDATE_TIME = DateTime.Now
                    });
            }
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.EnableDevice 方法
         */
        public async Task EnableDevice(string id)
        {
            await database.From<T_DEVICE_MAIN>()
                .Where(d => d.DEVICE_ID == id)
                .Update(new
                {
                    DEVICE_FLAG = true,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.DisableDevice 方法
         */
        public async Task DisableDevice(string id)
        {
            await database.From<T_DEVICE_MAIN>()
                .Where(d => d.DEVICE_ID == id)
                .Update(new
                {
                    DEVICE_FLAG = false,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.RefreshDevice 方法
         */
        public async Task RefreshDevice(string id, Data data, DateTime? timestamp)
        {
            var parameters = new Parameters();
            if (data.Loaded.HasValue)
            {
                parameters.Add(nameof(T_DEVICE_MAIN.DEVICE_LOADED), data.Loaded.Value);
            }
            if (data.State.HasValue)
            {
                parameters.Add(nameof(T_DEVICE_MAIN.DEVICE_STATUS), data.State.ToString());
            }
            if (data.Error.HasValue)
            {
                parameters.Add(nameof(T_DEVICE_MAIN.DEVICE_ERROR), data.Error.Value);
            }
            if (data.Instruction.HasValue)
            {
                parameters.Add(nameof(T_DEVICE_MAIN.DEVICE_TASK), data.Instruction.Value);
            }
            if (data.Raw != null)
            {
                parameters.Add(nameof(T_DEVICE_MAIN.DEVICE_DATA), data.Raw.ToString(Formatting.None));
            }
            if (timestamp.HasValue)
            {
                parameters.Add(nameof(T_DEVICE_MAIN.DEVICE_STATUS_TIME), timestamp.Value);
            }
            if (parameters.Any())
            {
                parameters.Add(nameof(T_DEVICE_MAIN.UPDATE_TIME), DateTime.Now);
                await database.From<T_DEVICE_MAIN>()
                    .Where(d => d.DEVICE_ID == id)
                    .Update(parameters);
            }
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetRoutes 方法
         */
        public async Task<IEnumerable<Route>> GetRoutes()
        {
            return mapper.Map<IEnumerable<Route>>(await database.From<T_DEVICE_ROUTE>()
                .Where(r => r.ROUTE_FLAG == true)
                .Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetAllRoutes 方法
         */
        public async Task<IEnumerable<Route>> GetAllRoutes()
        {
            return mapper.Map<IEnumerable<Route>>(await database.From<T_DEVICE_ROUTE>().Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetRoutes 方法
         */
        public async Task<IEnumerable<Route>> GetRoutes(string device)
        {
            return mapper.Map<IEnumerable<Route>>(await database.From<T_DEVICE_ROUTE>()
                .Where(r => (r.ROUTE_START == device || r.ROUTE_END == device) && r.ROUTE_FLAG == true)
                .Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetRoutes 方法
         */
        public async Task<Route> GetRoute(int id)
        {
            return mapper.Map<Route>(await database.From<T_DEVICE_ROUTE>()
                .Where(r => r.ROUTE_ID == id)
                .Single());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetRoutes 方法
         */
        public async Task<Route> GetRoute(string start, string end)
        {
            return mapper.Map<Route>(await database.From<T_DEVICE_ROUTE>()
                .Where(r => r.ROUTE_START == start && r.ROUTE_END == end)
                .Single());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetOppositeRoute 方法
         */
        public async Task<Route> GetOppositeRoute(int id)
        {
            var route = await database.From<T_DEVICE_ROUTE>()
                .Where(r => r.ROUTE_ID == id)
                .Single();
            return route == null ? null :
                mapper.Map<Route>(await database.From<T_DEVICE_ROUTE>()
                .Where(r => r.ROUTE_START == route.ROUTE_END && r.ROUTE_END == route.ROUTE_START)
                .Single());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.LoadRoute 方法
         */
        public async Task LoadRoute(int id, int loading)
        {
            int loaded = (await database.From<T_DEVICE_ROUTE>()
                .Lock(Lock.Ulock)   // 原因同设备占用
                .Where(r => r.ROUTE_ID == id)
                .Single(r => new { r.ROUTE_LOAD }))
                .ROUTE_LOAD;
            loaded = Math.Max(0, loaded + loading);
            await database.From<T_DEVICE_ROUTE>()
                .Where(r => r.ROUTE_ID == id)
                .Update(new
                {
                    ROUTE_LOAD = loaded,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.UpdateRoute 方法
         */
        public async Task UpdateRoute(int id, bool healthy, string triggerDevice, string healthState, int? errorCode)
        {
            await database.From<T_DEVICE_ROUTE>()
                .Where(r => r.ROUTE_ID == id && r.ROUTE_STATUS != healthy)
                .Update(new
                {
                    ROUTE_STATUS = healthy,
                    HEALTH_CHANGED_AT = DateTime.Now,
                    HEALTH_CHANGE_DEVICE = triggerDevice,
                    HEALTH_CHANGE_STATE = healthState,
                    HEALTH_CHANGE_ERROR = errorCode,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.EnableRoutes 方法
         */
        public async Task EnableRoutes(int[] id, string changedBy)
        {
            if (id.Length == 0) return;
            await database.From<T_DEVICE_ROUTE>()
                .Where(r => id.Contains(r.ROUTE_ID) && r.ROUTE_FLAG == false)
                .Update(new
                {
                    ROUTE_FLAG = true,
                    FLAG_CHANGED_AT = DateTime.Now,
                    FLAG_CHANGE_SOURCE = RouteFlagSource.Route,
                    FLAG_CHANGED_BY = changedBy,
                    FLAG_CHANGE_DEVICE = (string)null,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.RestoreRoutes 方法
         */
        public async Task RestoreRoutes(int[] id, string changedBy, string triggerDevice)
        {
            if (id.Length == 0) return;
            await database.From<T_DEVICE_ROUTE>()
                .Where(r => id.Contains(r.ROUTE_ID) && r.ROUTE_FLAG == false &&
                    (r.FLAG_CHANGE_SOURCE == null || r.FLAG_CHANGE_SOURCE != RouteFlagSource.Route))
                .Update(new
                {
                    ROUTE_FLAG = true,
                    FLAG_CHANGED_AT = DateTime.Now,
                    FLAG_CHANGE_SOURCE = RouteFlagSource.Device,
                    FLAG_CHANGED_BY = changedBy,
                    FLAG_CHANGE_DEVICE = triggerDevice,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.DisableRoutes 方法
         */
        public async Task DisableRoutes(int[] id, string source, string changedBy, string triggerDevice)
        {
            if (id.Length == 0) return;
            await database.From<T_DEVICE_ROUTE>()
                .Where(r => id.Contains(r.ROUTE_ID) && r.ROUTE_FLAG == true)
                .Update(new
                {
                    ROUTE_FLAG = false,
                    FLAG_CHANGED_AT = DateTime.Now,
                    FLAG_CHANGE_SOURCE = source,
                    FLAG_CHANGED_BY = changedBy,
                    FLAG_CHANGE_DEVICE = triggerDevice,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.ArchiveError 方法
         */
        public async Task ArchiveError(string device, int error, DateTime start, DateTime end, Instruction instruction = null, string location = null)
        {
            location ??= instruction?.currentLocation;
            var timestamp = DateTime.Now;
            await database.From<T_DEVICE_ERROR>().Add(new()
            {
                ERROR_DEVICE = device,
                ERROR_CODE = error,
                ERROR_START = start,
                ERROR_END = end,
                ERROR_TASK = instruction?.Number,
                ERROR_BARCODE = instruction?.Barcode,
                ERROR_LOCATION = string.IsNullOrWhiteSpace(location) ? device : location,
                ERROR_REMARK = instruction == null ? null : $"{instruction.Type} {instruction.Original} → {instruction.Destination}",
                CREATE_TIME = timestamp,
                UPDATE_TIME = timestamp
            });
        }
    }
}
