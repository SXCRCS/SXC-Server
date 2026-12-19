using Kean.Domain.Device.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Repositories
{
    /// <summary>
    /// 四向车仓库：T_DEVICE_MAIN 中 DEVICE_TYPE = FourWayVehicle 的行（原 WCS_DEVICE 表）
    /// </summary>
    public interface IWcsDevieRepository
    {
        /// <summary>
        /// 获取所有四向车
        /// </summary>
        Task<List<WCSDEVICE>> GetWCSDeviceList();

        /// <summary>
        /// 按车号获取；没有返回空
        /// </summary>
        Task<WCSDEVICE> GetWCSDevice(int RMSname);

        /// <summary>
        /// 按车号获取；没有返回空
        /// </summary>
        Task<WCSDEVICE> GetDevice(string id);

        /// <summary>
        /// 获取所有四向车
        /// </summary>
        Task<IEnumerable<WCSDEVICE>> GetDevices();

        /// <summary>
        /// 按车号获取，返回 0 或 1 台
        /// </summary>
        Task<IEnumerable<WCSDEVICE>> GetDevices(int inVehicalNo);

        /// <summary>
        /// 记录车的故障码（多个以分号分隔，取第一个）和时间
        /// </summary>
        Task UpdateDeviceState(int id, string strDeviceStatus);
    }
}
