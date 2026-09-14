using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Repositories
{
    /// <summary>
    /// WCS_Device 表
    /// </summary>
    public interface IWcsDevieRepository
    {
        /// <summary>
        /// 获取所有的货位信息
        /// </summary>
        /// <returns>设备信息</returns>
        Task<List<WCSDEVICE>> GetWCSDeviceList();

        /// <summary>
        /// 通过车号去出Base表中当前车的所有信息
        /// </summary>
        /// <param name="RMSname"></param>
        /// <returns></returns>
        Task<WCSDEVICE> GetWCSDevice(int RMSname);


        /// <summary>
        /// 取出禁用的货位  1 是禁用 0是启用
        /// </summary>
        /// <param name="RMSname"></param>
        /// <returns></returns>

        Task<List<WCSDEVICE>> GetWCSDeviceinfo(string RMSname);



        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <param name="id">设备号</param>
        /// <returns>设备信息</returns>
        Task<WCSDEVICE> GetDevice(string id);


    



        /// <summary>
        /// 获取设备信息
        /// </summary>
        /// <returns>设备信息</returns>
        Task<IEnumerable<Models.WCSDEVICE>> GetDevices();

        /// <summary>
        /// 所有车用一个驱动
        /// </summary>
        /// <param name="inVehicalNo"></param>
        /// <returns></returns>
        Task<IEnumerable<Models.WCSDEVICE>> GetDevices(int inVehicalNo);

        /// <summary>
        /// 修改设备禁用  0 正常  1禁用
        /// </summary>
        /// <param name="cell"></param>
        /// <param name="state"></param>
        /// <returns></returns>
        Task UpdateState(string cell, int state);

        /// <summary>
        /// 修改WCS_Device表状态
        /// </summary>
        /// <param name="id"></param>
        /// <param name="strDeviceStatus"></param>
        /// <returns></returns>
        Task UpdateDeviceState(int id , string strDeviceStatus);

        /// <summary>
        /// 通过设备号修改充电桩
        /// </summary>
        /// <param name="id"></param>
        /// <param name="state"></param>
        /// <returns></returns>
        Task<bool> UpdateStateByID(string id, int state);

    }
}
