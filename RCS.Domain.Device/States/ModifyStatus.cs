using Google.Protobuf.WellKnownTypes;
using Kean.Domain.Device.algorithmKUn;
using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Org.BouncyCastle.Pqc.Crypto.Lms;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using static Azure.Core.HttpHeader;

namespace Kean.Domain.Device.States
{
    /// <summary>
    /// 修改设备状态的方法   包括更新WMS任务状态   是scope 作用域 每个人用自己的作用域  用完是销毁
    /// 1.修改设备 状态也是自己就是自己 就行  互相影响  是这么组织的的解耦
    /// 2.修改IO_Control  也这么用
    /// </summary>
    public class ModifyStatus
     (
        // IServiceProvider serviceProvider,
        //ILogger<ModifyStatus> _logger,
        //CommonOption commonOption
      )
    {


        //IIOCotrolRepository iOCotrolRepository = serviceProvider.GetService<IIOCotrolRepository>();

        /// <summary>
        /// 修改IO_Control 的状态  更新 CONTROL_STATUS 的值 
        /// </summary>
        /// <param name="intControlID"></param>
        /// <param name="intStatus"></param>
        /// <returns></returns>
        //public async Task<bool> UpdateWmsIO_ControlStatus(int intControlID, int intStatus)
        //{
        //    var re = await iOCotrolRepository.updateWMSIO_ControlStatus(intControlID, intStatus);
        //    return re;
        //}





       







    }
}
