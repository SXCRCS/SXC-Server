using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Repositories
{
    public interface IRmsChangeLayerRepository
    {

        /// <summary>
        /// 车换层 预约锁
        /// </summary>
        /// <returns></returns>
        Task<List<RmsChangeLayer>> selectChangerLayerLocked();

        Task<RmsChangeLayer> selectSingleChangerLayerLocked(int intVehicleNumber);

        Task<RmsChangeLayer> selectSingleChangerLayerLockedLift(int intVehicleNumber);


        Task<RmsChangeLayer> selectSingleCLockedLift(int intLiftNumber);

        Task<bool> UpdateVehicleLocked(int intVehicleNumber,int intChangerValue,int intLift);

        Task<bool> UpdateVehicleClearLocked(int intVehicleNumber);

    }
}
