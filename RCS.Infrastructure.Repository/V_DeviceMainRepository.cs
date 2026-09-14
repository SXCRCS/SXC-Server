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
    public class V_DeviceMainRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database // 默认数据库
    ) : Domain.Device.Repositories.IV_DeviceMainRepository
    {



        public async Task<IEnumerable<Vdevice>> GetVDevices(string Id)
        {
            return mapper.Map<IEnumerable<Vdevice>>(await database.From<V_DEVICE_MAIN>().Where(c=>c.DEVICE_ID == Id).Select());
        }




    }
}
