using Kean.Application.Query.ViewModels;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace Kean.Application.Query
{
    /// <summary>
    /// shk：设备列表拼装，代替原视图 V_DEVICE_MAIN。
    /// 普通设备直接取 T_DEVICE_MAIN；四向车的配置在 T_DEVICE_MAIN，实时状态以 rms_vehicles 为准。
    /// </summary>
    public static class DeviceListView
    {
        /// <summary>四向车在 T_DEVICE_MAIN 里的类型，与 DeviceType.FourWayVehicle 同名（查询层不引用设备领域层，tests/DeviceMerge.Tests 校验两者一致）</summary>
        public const string VehicleType = "FourWayVehicle";

        /// <summary>四向车对前端显示的类型：沿用原视图的 Rgv，前端按它识别四向车</summary>
        public const string VehicleViewType = "Rgv";

        /// <summary>rms_vehicles.rms_status：故障 / 维护 / 离线</summary>
        private const int Fault = 30;

        /// <summary>
        /// 把四向车的实时状态填进设备列表
        /// </summary>
        /// <param name="devices">T_DEVICE_MAIN 的全部设备</param>
        /// <param name="vehicles">rms_vehicles 的全部车</param>
        public static IEnumerable<Device> Compose(IEnumerable<Device> devices, IEnumerable<rms_vehicles> vehicles)
        {
            var live = vehicles.ToDictionary(v => v.rms_id.ToString(CultureInfo.InvariantCulture));
            foreach (var device in devices)
            {
                if (device.Type == VehicleType)
                {
                    live.TryGetValue(device.Id.Trim(), out var v);
                    device.Type = VehicleViewType;
                    device.Driver = device.Parameter = device.Routes = device.Locked = string.Empty;
                    device.Data = "{}";
                    device.Loaded = 0;
                    device.State = State(v);
                    device.Error = v?.rms_status == Fault ? Fault : 0;
                    device.Instruction = v?.task_no ?? 0;
                    device.Enabled = device.Enabled && v != null && v.connected != 0;
                    device.Timestamp = v?.update_time ?? device.Timestamp;
                }
                yield return device;
            }
        }

        /// <summary>
        /// 车表状态换算成设备状态（作业中：内核写 2，旧程序写 3）；车表里没有这台车按离线
        /// </summary>
        public static string State(rms_vehicles v) => v switch
        {
            null or { connected: 0 } => "Offline",
            { rms_status: Fault } => "Error",
            { batteing: 1 } => "Charging",
            { rms_status: 2 or 3 } => "Running",
            { rms_status: 999 } => "Finished",
            _ => "Idle",
        };

        /// <summary>
        /// 按条件筛选（不区分大小写，与原来在数据库里比较一致）
        /// </summary>
        public static IEnumerable<Device> Filter(IEnumerable<Device> devices, string id, string type, string state) => devices.Where(d =>
            (id == null || Same(d.Id, id)) && (type == null || Same(d.Type, type)) && (state == null || Same(d.State, state)));

        /// <summary>
        /// 排序、分页。sort 为属性名，前面加 ~ 表示倒序；没有或不认识时按设备号
        /// </summary>
        public static IEnumerable<Device> SortAndPage(IEnumerable<Device> devices, string sort, int? offset, int? limit)
        {
            var descending = sort?.StartsWith('~') == true;
            var property = string.IsNullOrEmpty(sort) ? null : typeof(Device).GetProperty(descending ? sort[1..] : sort,
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            var sorted = devices.OrderBy(d => d.Id, StringComparer.OrdinalIgnoreCase);
            if (property != null)
            {
                sorted = (descending ? devices.OrderByDescending(d => property.GetValue(d)) : devices.OrderBy(d => property.GetValue(d)))
                    .ThenBy(d => d.Id, StringComparer.OrdinalIgnoreCase);
            }
            IEnumerable<Device> result = sorted;
            if (offset.HasValue)
            {
                result = result.Skip(offset.Value);
            }
            return limit.HasValue ? result.Take(limit.Value) : result;
        }

        private static bool Same(string left, string right) => string.Equals(left?.TrimEnd(), right.TrimEnd(), StringComparison.OrdinalIgnoreCase);
    }
}
