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
    /// 表示设备仓库
    /// </summary>
    public interface IRmsvehiclesRepository
    {
      /// <summary>
      /// Update KUn 2.0 取出所有车信息
      /// </summary>
      /// <returns></returns>
        Task<IEnumerable<Models.Rms_vehicles>> GetRMS();

        /// <summary>
        /// 获取车表的list集合
        /// Update KUn 2.0  取出车表中所有车的信息
        /// </summary>
        /// <returns></returns>
        Task<List<Models.Rms_vehicles>> GetRMSVehicleList();

        /// <summary>
        /// 通过车号 取出当前车的所有信息
        /// 取出当前车号的所有信息 Update KUn 2.0
        /// </summary>
        /// <param name="rmsNo"></param>
        /// <returns></returns>
        Task<Rms_vehicles> GetRmsVehicle(int rmsNo);


        /// <summary>
        /// 判断当前位置有没有车 Kevin
        /// </summary>
        /// <param name="currentCell"></param>
        /// <returns></returns>
        Task<IEnumerable<Rms_vehicles>> GetCurrentCellRmsVehicle(string currentCell);

        /// <summary>
        /// 返回除了自己所有非运行中车当前位置  拼串
        /// </summary>
        /// <param name="currenlayer"></param>
        /// <param name="intVhicleNo"></param>
        /// <returns></returns>
        Task<List<string>> GetCurrentCellRmsVehicleExcptSelf(int currenlayer,int intVhicleNo);
        /// <summary>
        /// 获取当前层所有车的信息
        /// </summary>
        /// <param name="currentCell"></param>
        /// <returns></returns>
        Task<List<Rms_vehicles>> GetCurrentLayerRmsVehicle(int Layer);
        /// <summary>
        /// 取出有没有车在当前将要锁定点的  不是自己车的
        /// </summary>
        /// <param name="Layer"></param>
        /// <returns></returns>
        Task<List<Rms_vehicles>> GetwaitOtherRmsNo(string willLockCell, int DeviceNo);


        /// <summary>
        /// 取出所有充电的车
        /// </summary>
        /// <returns></returns>
        Task<List<Rms_vehicles>> GetAllbatteing();

        /// <summary>
        /// Update KUn 3.0
        /// 当前层所有禁用的车
        /// </summary>
        /// <param name="intLayer"></param>
        /// <returns></returns>
        Task<int> GetAllForBiddenCar(int intLayer);


        /// <summary>
        /// 更新车表中的信息
        /// </summary>
        /// <param name="rms_Vehicles"></param>
        /// <returns></returns>
        Task<bool> updateRmsvehicleTable(Rms_vehicles rms_Vehicles, int intDevice, string strCurrentCell);


        /// <summary>
        /// 单车禁用   和 禁用解除
        /// </summary>
        /// <param name="intRmsNo"></param>
        /// <param name="value"></param>
        /// <returns></returns>
        Task<bool> updateRmsvehicleSingleForbidden(int intRmsNo,int value);
    }
}
