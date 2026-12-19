using Kean.Domain.Device.Models;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Domain.Device.Checks
{
    /// <summary>
    /// shk：四向车配置校验（T_DEVICE_MAIN 中 DEVICE_TYPE = FourWayVehicle 的行）
    /// </summary>
    public static class FourWayVehicleCheck
    {
        /// <summary>
        /// 车载设备号：参数 tcpNo，没配取 RCS 设备号
        /// </summary>
        public static int VehicleNo(WCSDEVICE device) => device.Parameter?.Value<int?>("tcpNo") ?? device.DeviceNo;

        /// <summary>
        /// 检查车载号范围（1~255，报文里只有一个字节）和重复。重复会让两台车的报文串到一起，不能带着问题启动。
        /// </summary>
        /// <returns>问题说明；没有问题返回空集合</returns>
        public static IReadOnlyList<string> Problems(IEnumerable<WCSDEVICE> devices)
        {
            var list = devices.Select(d => (d.DeviceId, No: VehicleNo(d))).ToList();
            return
            [
                .. list.Where(d => d.No is < 1 or > 255).Select(d => $"车 {d.DeviceId} 的 tcpNo = {d.No}，应为 1~255"),
                .. list.GroupBy(d => d.No).Where(g => g.Count() > 1).Select(g => $"车 {string.Join("、", g.Select(d => d.DeviceId))} 的 tcpNo 都是 {g.Key}"),
            ];
        }
    }
}
