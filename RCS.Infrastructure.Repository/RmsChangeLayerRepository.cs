using AutoMapper;
using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Org.BouncyCastle.Ocsp;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static System.Collections.Specialized.BitVector32;
using static System.Runtime.InteropServices.JavaScript.JSType;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 设备仓库
    /// </summary>
    public class RmsChangeLayerRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库

    ) : Domain.Device.Repositories.IRmsChangeLayerRepository
    {



        public async Task<List<RmsChangeLayer>> selectChangerLayerLocked()
        {

            return mapper.Map<List<RmsChangeLayer>>(await database.From<T_FORCECHANGELAYER>().Where(a => a.ChangeLayerLocked !=0).Select());
        }


        public async Task<RmsChangeLayer> selectSingleChangerLayerLocked(int intVehicleNumber)
        {
            return mapper.Map<RmsChangeLayer>(await database.From<T_FORCECHANGELAYER>().Where(a => a.ChangeLayerLocked != 0 && a.VehicleNumberID == intVehicleNumber).Single());
        }

        public async Task<RmsChangeLayer> selectSingleChangerLayerLockedLift(int intVehicleNumber)
        {

            //var a = await database.From<T_FORCECHANGELAYER>().Where(a => a.LockedLift != 0 && a.VehicleNumberID == intVehicleNumber).Single();
            // return mapper.Map<RmsChangeLayer>(a);
            return mapper.Map<RmsChangeLayer>(await database.From<T_FORCECHANGELAYER>().Where(a => a.LockedLift != 0 && a.VehicleNumberID == intVehicleNumber).Single());
        }

        public async Task<RmsChangeLayer> selectSingleCLockedLift(int intLiftNumber)
        {
            return mapper.Map<RmsChangeLayer>(await database.From<T_FORCECHANGELAYER>().Where(a => a.ChangeLayerLocked != 0 &&  a.LockedLift == intLiftNumber).Single());
        }


        public async Task<bool> UpdateVehicleLocked(int intVehicleNumber, int intChangerValue, int intLift)
        {
            var id = await database.From<T_FORCECHANGELAYER>()
                      .Where(d =>d.VehicleNumberID == intVehicleNumber && d.ChangeLayerLocked != intChangerValue)
                      .Update(new
                      {
                          ChangeLayerLocked = intChangerValue,
                          LockedLift = intLift
                      });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }

        }




        public async Task<bool> UpdateVehicleClearLocked(int intVehicleNumber)
        {

            var id = await database.From<T_FORCECHANGELAYER>()
                          .Where(d => d.LockedLift == intVehicleNumber )
                          .Update(new
                          {
                              ChangeLayerLocked = 0,
                              LockedLift = 0
                          });
            if (id > 0)
            {
                return true;
            }
            else
            {
                return false;
            }

        }










    }
}
