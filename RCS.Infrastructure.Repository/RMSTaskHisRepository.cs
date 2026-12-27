using Kean.Domain.Device.Repositories;
using Kean.Infrastructure.Database;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 车任务历史仓库
    /// </summary>
    public class RMSTaskHisRepository(
        IDefaultDb database,            // 默认数据库
        IRMSTaskRepository rmsTasks     // 四向车任务仓库
    ) : Domain.Device.Repositories.IRMSTaskHisRepository
    {
        /*
         * 实现 Kean.Domain.Device.Repositories.IRMSTaskHisRepository.ArchiveRmsTask 方法
         * 开始时间 = 完成任务的这台车收到第一段命令的时刻（换过车的不算前一台车）；没有分段记录时用 rms_tasks.start_time（作业派给车的时刻）
         * 已结束的分段会定时迁入 device_task_his，第一段多半已在历史表，两张表取较早的
         * 完成的当前货位记终点；取消的货不一定到了终点，保留原值
         * 历史表主键沿用 rms_tasks.Task_id，重复归档覆盖
         */
        public async Task ArchiveRmsTask(long taskNo, DateTime endTime, int status)
        {
            // 先占住业务单这一行再写历史：人工完成、取消也是先改业务单，同一张单两边同时收尾就一个等一个，不会互相等
            if (await rmsTasks.GetTaskId(taskNo) is { } id && await database.From<rms_tasks>().Lock(Lock.Ulock).Where(t => t.Task_id == id).Single() is { } task)
            {
                DateTime? startTime = task.start_time;
                if (task.job_id != null)
                {
                    var live = await database.From<device_task>()
                        .Where(d => d.job_id == task.job_id && d.rms_id == task.Rms_Id)
                        .OrderBy(d => d.created_at_utc, Order.Ascending)
                        .Single();
                    var archived = await database.From<device_task_his>()
                        .Where(d => d.job_id == task.job_id && d.rms_id == task.Rms_Id)
                        .OrderBy(d => d.created_at_utc, Order.Ascending)
                        .Single();
                    var firstAt = new[] { live?.created_at_utc, archived?.created_at_utc }.Where(t => t.HasValue).Min();
                    if (firstAt.HasValue)
                    {
                        startTime = DateTime.SpecifyKind(firstAt.Value, DateTimeKind.Utc).ToLocalTime();
                    }
                }

                await database.From<rms_tasks_his>().Where(h => h.Task_id == task.Task_id).Delete();
                await database.From<rms_tasks_his>()
                    .Add(new()
                    {
                        Task_id = task.Task_id,
                        Task_no = task.Task_no,
                        Relative_task_no = task.Relative_task_no,
                        Start_Device = task.Start_Device,
                        Start_cell = task.Start_cell,
                        End_Device = task.End_Device,
                        End_Cell = task.End_Cell,
                        Current_Cell = status == 999 ? task.End_Cell : task.Current_Cell,
                        Rms_Id = task.Rms_Id,
                        Rms_no = task.Rms_no,
                        pallet_barcode = task.pallet_barcode,
                        status = status,
                        origin_pallet_barcode = task.origin_pallet_barcode,
                        deal_flag = task.deal_flag,
                        task_level = task.task_level,
                        remark = task.remark?.StartsWith('{') == true ? "-" : task.remark,   // 等待原因（JSON）只对没结束的单有意义
                        task_kind = task.task_kind,
                        br_back = task.br_back,
                        start_time = startTime,
                        end_time = endTime,
                        create_time = task.create_time,
                        update_time = endTime,
                        wait_rms = task.wait_rms,
                        suspend = task.suspend,
                        wms_flag = task.wms_flag,
                        Start_Z = task.Start_Z,
                        End_Z = task.End_Z,
                        job_id = task.job_id
                    });
            }
        }
    }
}
