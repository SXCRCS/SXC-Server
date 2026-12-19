using AutoMapper;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 四向车仓库：T_DEVICE_MAIN 中 DEVICE_TYPE = FourWayVehicle 的行
    /// </summary>
    public class WcsDevieRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : Domain.Device.Repositories.IWcsDevieRepository
    {
        /*
         * 实现 Kean.Domain.Device.Repositories.IWcsDevieRepository.GetWCSDeviceList 方法
         */
        public async Task<List<WCSDEVICE>> GetWCSDeviceList()
        {
            return Map(await Vehicles().Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IWcsDevieRepository.GetWCSDevice 方法
         */
        public async Task<WCSDEVICE> GetWCSDevice(int RMSname)
        {
            var id = RMSname.ToString(CultureInfo.InvariantCulture);
            return Map(await Vehicles().Where(d => d.DEVICE_ID == id).Select()).FirstOrDefault();
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IWcsDevieRepository.GetDevice 方法
         */
        public Task<WCSDEVICE> GetDevice(string id) => GetWCSDevice(Convert.ToInt32(id));

        /*
         * 实现 Kean.Domain.Device.Repositories.IWcsDevieRepository.GetDevices 方法
         */
        public async Task<IEnumerable<WCSDEVICE>> GetDevices() => await GetWCSDeviceList();

        /*
         * 实现 Kean.Domain.Device.Repositories.IWcsDevieRepository.GetDevices 方法
         */
        public async Task<IEnumerable<WCSDEVICE>> GetDevices(int inVehicalNo)
        {
            return await GetWCSDevice(inVehicalNo) is { } device ? [device] : [];
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IWcsDevieRepository.UpdateDeviceState 方法
         */
        public async Task UpdateDeviceState(int id, string strDeviceStatus)
        {
            if (!int.TryParse(strDeviceStatus?.Split(';')[0], out var error))
            {
                return;
            }
            var device = id.ToString(CultureInfo.InvariantCulture);
            await Vehicles()
                .Where(d => d.DEVICE_ID == device && d.DEVICE_ERROR != error)
                .Update(new
                {
                    DEVICE_ERROR = error,
                    DEVICE_STATUS_TIME = DateTime.Now,
                    UPDATE_TIME = DateTime.Now
                });
        }

        /*
         * T_DEVICE_MAIN 中的四向车
         */
        private ISchema<T_DEVICE_MAIN> Vehicles()
        {
            var vehicle = nameof(DeviceType.FourWayVehicle);
            return database.From<T_DEVICE_MAIN>().Where(d => d.DEVICE_TYPE == vehicle);
        }

        /*
         * 逐行映射：配错的行要能从异常里看出是哪台车
         */
        private List<WCSDEVICE> Map(IEnumerable<T_DEVICE_MAIN> rows)
        {
            var devices = new List<WCSDEVICE>();
            foreach (var row in rows)
            {
                try
                {
                    var device = mapper.Map<WCSDEVICE>(row);
                    devices.Add(device.Driver != null ? device : throw new InvalidOperationException($"找不到驱动 {row.DEVICE_DRIVER}"));
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException($"T_DEVICE_MAIN 里的四向车 {row.DEVICE_ID} 配置不对：设备号要是数字，DEVICE_PARAMS 要是 JSON，DEVICE_DRIVER 要存在。{ex.GetBaseException().Message}", ex);
                }
            }
            return devices;
        }
    }
}
