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
        /// 车任务完成或取消时把 rms_tasks 当前行记到 rms_tasks_his（删行之前调用）
        /// </summary>
        /// <param name="taskNo">任务号</param>
        /// <param name="endTime">完成或取消时间</param>
        /// <param name="status">结束状态：999 完成，900 取消</param>
        Task ArchiveRmsTask(long taskNo, DateTime endTime, int status);



    }
}
