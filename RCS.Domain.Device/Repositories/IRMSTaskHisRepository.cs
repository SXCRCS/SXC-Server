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
        /// 车任务完成时把 rms_tasks 当前行记到 rms_tasks_his（删行之前调用）
        /// </summary>
        /// <param name="taskNo">任务号</param>
        /// <param name="endTime">完成时间</param>
        Task ArchiveRmsTask(long taskNo, DateTime endTime);



    }
}
