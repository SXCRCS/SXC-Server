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
    public interface IRMSTaskHisRepository
    {

        /// <summary>
        /// 历史表中添加记录
        /// </summary>
        /// <param name="bean"></param>
        /// <returns></returns>
        Task<bool> InsertRmsTask(RMSTasks bean);



    }
}
