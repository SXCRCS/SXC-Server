using Kean.Infrastructure.Database.Repository.Default;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 车任务历史仓库
    /// </summary>
    public class RMSTaskHisRepository(
        IDefaultDb database // 默认数据库
    ) : Domain.Device.Repositories.IRMSTaskHisRepository
    {
        /*
         * 实现 Kean.Domain.Device.Repositories.IRMSTaskHisRepository.ArchiveRmsTask 方法
         * 开始时间 = 完成任务的这台车收到第一段命令的时刻（换过车的不算前一台车）；没有分段记录时用 rms_tasks.start_time（作业派给车的时刻）
         * 历史表主键沿用 rms_tasks.Task_id，重复归档覆盖
         */
        public async Task ArchiveRmsTask(long taskNo, DateTime endTime)
        {
            var firstSent = (await database.QueryAsync<DateTime?>("""
                SELECT MIN(d.created_at_utc) FROM dbo.rms_tasks t
                JOIN dbo.device_task d ON d.job_id = t.job_id AND d.rms_id = t.Rms_Id AND d.created_at_utc >= DATEADD(DAY, -30, SYSUTCDATETIME())
                WHERE t.Task_no = @TaskNo;
                """, new { TaskNo = taskNo })).FirstOrDefault();
            DateTime? startTime = firstSent.HasValue ? DateTime.SpecifyKind(firstSent.Value, DateTimeKind.Utc).ToLocalTime() : null;

            await database.ExecuteAsync("""
                DELETE h FROM dbo.rms_tasks_his h JOIN dbo.rms_tasks t ON t.Task_id = h.Task_id WHERE t.Task_no = @TaskNo;
                INSERT INTO dbo.rms_tasks_his
                    (Task_id, Task_no, Relative_task_no, Start_Device, Start_cell, End_Device, End_Cell, Current_Cell, Rms_Id, Rms_no,
                     pallet_barcode, status, origin_pallet_barcode, deal_flag, task_level, remark, task_kind, br_back, start_time, end_time,
                     create_time, update_time, wait_rms, suspend, wms_flag, Start_Z, End_Z, job_id)
                SELECT Task_id, Task_no, Relative_task_no, Start_Device, Start_cell, End_Device, End_Cell, End_Cell, Rms_Id, Rms_no,
                       pallet_barcode, 999, origin_pallet_barcode, deal_flag, task_level, remark, task_kind, br_back, COALESCE(@StartTime, start_time), @EndTime,
                       create_time, @EndTime, wait_rms, suspend, wms_flag, Start_Z, End_Z, job_id
                FROM dbo.rms_tasks WHERE Task_no = @TaskNo;
                """, new { TaskNo = taskNo, StartTime = startTime, EndTime = endTime });
        }
    }
}
