using AutoMapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.NoSql.Redis;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 对四向车货位表的查询操作
    /// </summary>
    public class WcsDevieRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库

    ) : Domain.Device.Repositories.IWcsDevieRepository
    {
        public async Task<List<WCSDEVICE>> GetWCSDeviceList()
        {
            //return mapper.Map<IEnumerable<WCSDEVICE>>(await database.From<WCS_DEVICE>().Select()).ToList();
            return mapper.Map<List<WCSDEVICE>>(await database.From<WCS_DEVICE>().Select());
        }



        public async Task<WCSDEVICE> GetWCSDevice(int RMSname)
        {

            //return mapper.Map<IEnumerable<WCSDEVICE>>(await database.From<WCS_DEVICE>().Where(a=> a.DeviceId == RMSname).Select()).FirstOrDefault();
            return mapper.Map<WCSDEVICE>(await database.From<WCS_DEVICE>().Where(a=> a.DeviceId == RMSname).Single());

        }

        /// <summary>
        /// 取出充电位被禁用了没 0启用  1 禁用
        /// </summary>
        /// <param name="RMSname"></param>
        /// <returns></returns>
        public async Task<List<WCSDEVICE>> GetWCSDeviceinfo(string RMSname)
        {

            //return mapper.Map<IEnumerable<WCSDEVICE>>(await database.From<WCS_DEVICE>().Where(a => a.device_name == RMSname && a.DEVCE_DISABLE !=0).Select()).ToList();
            return mapper.Map<List<WCSDEVICE>>(await database.From<WCS_DEVICE>().Where(a => a.device_name == RMSname && a.DEVCE_DISABLE !=0).Select());
        }

        /*
         * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevice 方法
         */
        public async Task<WCSDEVICE> GetDevice(string id)
        {
            return mapper.Map<WCSDEVICE>(await database.From<WCS_DEVICE>()
                .Where(d => d.DeviceId == Convert.ToInt32(id))
                .Single());
        }

  

        /*
  * 实现 Kean.Domain.Device.Repositories.IDeviceRepository.GetDevices 方法
  */
        public async Task<IEnumerable<WCSDEVICE>> GetDevices()
        {
            return mapper.Map<IEnumerable<WCSDEVICE>>(await database.From<WCS_DEVICE>().Select());
        }

        /// <summary>
        /// 固定车号
        /// </summary>
        /// <param name="inVehicalNo"></param>
        /// <returns></returns>
        public async Task<IEnumerable<WCSDEVICE>> GetDevices(int inVehicalNo)
        {


            return mapper.Map<IEnumerable<WCSDEVICE>>(await database.From<WCS_DEVICE>().Where(a=>a.DeviceId == inVehicalNo).Select());
        }



        /// <summary>
        /// 修改当前设备禁用不禁用的 0 不禁用  1 禁用
        /// 用base表的name字段当作
        /// </summary>
        /// <param name="cell"></param>
        /// <param name="state"></param>
        /// <returns></returns>
        public async Task UpdateState(string  cell, int state)
        {
            await database.From<WCS_DEVICE>()
                .Where(t => t.device_name == cell&& t.DEVCE_DISABLE != state)
                .Update(new
                {
                    DEVCE_DISABLE = state.ToString(),
                   
                });
        }
        /// <summary>
        /// 修改车表状态
        /// </summary>
        /// <param name="id"></param>
        /// <param name="strDeviceStatus"></param>
        /// <returns></returns>
        public async Task UpdateDeviceState(int id, string strDeviceStatus)
        {
            await database.From<WCS_DEVICE>()
                   .Where(t => t.DeviceId == id && t.device_status != strDeviceStatus)
                   .Update(new
                   {
                       device_status = strDeviceStatus,
                       update_time = DateTime.Now

                   });

        }
        public async Task<bool> UpdateStateByID(string id, int state)
        {
            int deviceId = Convert.ToInt32(id);
          var re =   await database.From<WCS_DEVICE>()
                   .Where(t => t.DeviceId == deviceId && t.DEVCE_DISABLE != state)
                   .Update(new
                   {
                       DEVCE_DISABLE = state.ToString(),
                   });
            if (re>0)
            {
                return true;
            }
            return false;
        }




    }
}
