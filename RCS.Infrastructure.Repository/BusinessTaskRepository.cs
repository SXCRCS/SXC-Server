using AutoMapper;
using Dapper;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 业务任务表仓库（不管理事务提交，不夹带推送副作用）
    /// </summary>
    public class BusinessTaskRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        ILogger<BusinessTaskRepository> logger,
        ICellCommonRepository cells,              // 货位公共仓库
        IRmsInstructionsRepository rmsInstructions, // RMS 指令仓库
        IRMSTaskRepository rmsTasks,              // RMS 任务仓库
        IRMSTaskHisRepository rmsTasksHis,        // RMS 任务历史仓库
        IInstructionRepository instructions,      // 指令仓库
        IDeviceRepository devices                 // 设备仓库
    ) : Domain.Kernel.Repositories.IBusinessTaskRepository
    {
        private static RMSTasks Model(BusinessTask t) => new()
        {
            Task_no = t.TaskNo,
            Relative_task_no = t.RelativeTaskNo,
            Rms_Id = t.RmsId,
            Rms_no = t.RmsId,
            task_kind = t.TaskKind
        };

        /// <summary>扫描全部业务任务行</summary>
        public async Task<List<BusinessTask>> ScanTasksAsync()
        {
            logger.LogDebug("扫描业务任务表");
            var rows = await database.From<rms_tasks>().Select().ConfigureAwait(false);
            return mapper.Map<List<BusinessTask>>(rows);
        }

        /// <summary>条件绑定作业号（仅 job_id 为空时写入）</summary>
        public async Task<bool> TryBindJobAsync(long taskNo, string jobId, DateTime updateTime)
        {
            int n = await database.From<rms_tasks>()
                .Where(t => t.Task_no == taskNo && t.job_id == null)
                .Update(new { job_id = jobId, update_time = updateTime })
                .ConfigureAwait(false);
            return n > 0;
        }

        /// <summary>单事务批量条件绑定作业号（每片 200 行参数化 VALUES + OUTPUT inserted.Task_no）</summary>
        public async Task<HashSet<long>> BindJobsBatchAsync(IReadOnlyList<(long TaskNo, string JobId)> items, DateTime updateTime)
        {
            var bound = new HashSet<long>();
            if (items == null || items.Count == 0) return bound;

            const int chunkSize = 200;
            for (int offset = 0; offset < items.Count; offset += chunkSize)
            {
                int count = Math.Min(chunkSize, items.Count - offset);
                var sb = new StringBuilder(256 + count * 20);
                var dp = new DynamicParameters();
                dp.Add("@updateTime", updateTime, DbType.DateTime2);
                sb.Append("UPDATE t SET t.job_id = v.job_id, t.update_time = @updateTime OUTPUT inserted.Task_no FROM rms_tasks t INNER JOIN (VALUES ");
                for (int i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("(@t").Append(i).Append(",@j").Append(i).Append(')');
                    var item = items[offset + i];
                    dp.Add($"@t{i}", item.TaskNo, DbType.Int64);
                    dp.Add($"@j{i}", item.JobId, DbType.String);
                }
                sb.Append(") AS v(task_no, job_id) ON t.Task_no = v.task_no WHERE t.job_id IS NULL");
                var rows = await database.QueryAsync<long>(sb.ToString(), dp).ConfigureAwait(false);
                foreach (var taskNo in rows) bound.Add(taskNo);
            }
            return bound;
        }

        /// <summary>仅当状态或车号变化时更新进度（避免无意义刷新 update_time）；不覆盖业务刚写入的取消（900）/ 改车（600），只有改车处理完清回 0 时可以替换 600</summary>
        public async Task UpdateProgressIfChangedAsync(long taskNo, int status, int rmsId, DateTime updateTime)
        {
            var cur = await database.From<rms_tasks>()
                .Where(t => t.Task_no == taskNo)
                .Single()
                .ConfigureAwait(false);
            if (cur == null || (cur.status == status && cur.Rms_Id == rmsId && cur.Rms_no == rmsId))
            {
                return;
            }

            // 条件写在 UPDATE 里：上面读完之后业务才写入的取消 / 改车也不会被盖掉，留给下一轮扫描处理
            int replaceable = status == 0 ? 600 : 0;
            await database.From<rms_tasks>()
                .Where(t => t.Task_no == taskNo && (t.status < 600 || t.status == replaceable))
                .Update(new { status, Rms_Id = rmsId, Rms_no = rmsId, update_time = updateTime })
                .ConfigureAwait(false);
        }

        /// <summary>单事务批量更新进度（每片 200 行参数化 VALUES，仅变更行实际写入）；业务已写入取消（900）/ 改车（600）的行不动，留给下一轮扫描处理</summary>
        public async Task UpdateProgressBatchAsync(IReadOnlyList<(long TaskNo, int Status, int RmsId)> items, DateTime updateTime)
        {
            if (items == null || items.Count == 0) return;

            const int chunkSize = 200;
            for (int offset = 0; offset < items.Count; offset += chunkSize)
            {
                int count = Math.Min(chunkSize, items.Count - offset);
                var sb = new StringBuilder(256 + count * 28);
                var dp = new DynamicParameters();
                dp.Add("@updateTime", updateTime, DbType.DateTime2);
                sb.Append("UPDATE t SET t.status = v.status, t.Rms_Id = v.rms_id, t.Rms_no = v.rms_id, t.update_time = @updateTime FROM rms_tasks t INNER JOIN (VALUES ");
                for (int i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append("(@t").Append(i).Append(",@s").Append(i).Append(",@r").Append(i).Append(')');
                    var item = items[offset + i];
                    dp.Add($"@t{i}", item.TaskNo, DbType.Int64);
                    dp.Add($"@s{i}", item.Status, DbType.Int32);
                    dp.Add($"@r{i}", item.RmsId, DbType.Int32);
                }
                sb.Append(") AS v(task_no, status, rms_id) ON t.Task_no = v.task_no WHERE ISNULL(t.status, -1) < 600 AND (ISNULL(t.status, -1) <> v.status OR ISNULL(t.Rms_Id, -1) <> v.rms_id OR ISNULL(t.Rms_no, -1) <> v.rms_id)");
                await database.ExecuteAsync(sb.ToString(), dp).ConfigureAwait(false);
            }
        }

        /// <summary>【TCP车辆链路补齐方案 §6】条件写开始时间（等价旧 RmsTaskRunInstruction，但仅 start_time 为空时写入，保证每任务只首次生效）</summary>
        public async Task<bool> TryMarkStartedAsync(long taskNo, DateTime startTime)
        {
            int n = await database.From<rms_tasks>()
                .Where(t => t.Task_no == taskNo && t.start_time == null)
                .Update(new { start_time = startTime })
                .ConfigureAwait(false);
            return n > 0;
        }

        /// <summary>取货后更新起点货位状态，并返回是否需要推前端广播的提示</summary>
        public async Task<CellBroadcastHint> UpdateCellsForPickupAsync(BusinessTask task)
        {
            var start = await cells.GetCellFromZXY(task.StartCell).ConfigureAwait(false);
            if (start == null) return new CellBroadcastHint(false, "", 0);

            if (start.cell_type == 10 && start.double_fork == 1 && task.TaskKind != 1 && !string.IsNullOrEmpty(start.cell_code_wms))
            {
                var logic = await cells.SelectCellByCellWMS(start.cell_code_wms).ConfigureAwait(false);
                if (logic?.cell_code != null)
                {
                    await cells.UpdateCellIsDelete(logic.cell_code, false).ConfigureAwait(false);
                }
                return new CellBroadcastHint(false, "", 0);
            }

            await cells.UpdateCellStatusandRunStatus(start.cell_code, "0", "0").ConfigureAwait(false);
            return string.IsNullOrEmpty(start.cell_code)
                ? new CellBroadcastHint(false, "", 0)
                : new CellBroadcastHint(true, start.cell_code, 0);
        }

        /// <summary>放货后更新终点货位状态与条码，并返回是否需要推前端广播的提示</summary>
        public async Task<CellBroadcastHint> UpdateCellsForDropoffAsync(BusinessTask task)
        {
            var end = await cells.GetCellFromZXY(task.EndCell).ConfigureAwait(false);
            if (end == null) return new CellBroadcastHint(false, "", 0);

            if (end.cell_type == 10 && end.double_fork == 1 && (task.TaskKind == 2 || task.TaskKind == 3) && !string.IsNullOrEmpty(end.cell_code_wms))
            {
                await cells.UpdateCellIsDelete(end.cell_code, true).ConfigureAwait(false);
                return new CellBroadcastHint(false, "", 0);
            }

            await cells.UpdateCellStatusandRunStatus(end.cell_code, "1", "0").ConfigureAwait(false);
            await cells.UpdateBarcode(end.cell_code, task.Barcode).ConfigureAwait(false);
            return string.IsNullOrEmpty(end.cell_code)
                ? new CellBroadcastHint(false, "", 0)
                : new CellBroadcastHint(true, end.cell_code, 1);
        }

        /// <summary>人工取 / 放货：只改普通货位（cell_type = 1）的有货状态，状态已一致时不写</summary>
        public async Task<CellBroadcastHint> SetCellLoadedAsync(string cellCode, bool loaded)
        {
            var cell = await cells.GetCellFromZXY(cellCode).ConfigureAwait(false);
            if (cell is not { cell_type: 1 }) throw new InvalidOperationException($"WCS_CELL 中没有普通货位 {cellCode}");
            await cells.UpdateAsyncCellStatus(cell.cell_code, 1, loaded ? 1 : 0).ConfigureAwait(false);
            return new CellBroadcastHint(true, cell.cell_code, loaded ? 1 : 0);
        }

        /// <summary>完成任务：归档到 rms_tasks_his，删除小任务与 rms_tasks 行，并推进关联设备指令状态与路径负载</summary>
        public async Task CompleteTaskAndAdvanceInstructionsAsync(BusinessTask task)
        {
            var model = Model(task);
            await rmsTasksHis.ArchiveRmsTask(task.TaskNo, DateTime.Now).ConfigureAwait(false);
            await rmsInstructions.CompleteInstructionsTask(model).ConfigureAwait(false);
            await rmsTasks.DeleteRmsTask(model).ConfigureAwait(false);
            if (task.RelativeTaskNo == -1) return;

            var group = await instructions.GetInstructions((nameof(Instruction.Task), Convert.ToInt32(task.RelativeTaskNo))).ConfigureAwait(false);
            var cur = await instructions.GetInstruction((nameof(Instruction.Number), Convert.ToInt32(task.TaskNo))).ConfigureAwait(false);
            if (group != null && cur != null)
            {
                await instructions.UpdateState(cur.Id, InstructionState.Completed).ConfigureAwait(false);
                if (cur.Task > 0 && cur.Route > 0
                    && !(await instructions.GetInstructions((nameof(Instruction.Task), cur.Task)).ConfigureAwait(false))
                        .Any(i => i.Id != cur.Id && i.Route == cur.Route && i.State != InstructionState.Completed))
                {
                    await devices.LoadRoute(cur.Route, -1).ConfigureAwait(false);
                }

                var next = group.FirstOrDefault(i => i.Index == cur.Index + 1);
                if (next != null)
                {
                    await instructions.UpdateState(next.Id, InstructionState.Ready).ConfigureAwait(false);
                }
            }
        }

        /// <summary>取消任务：删除小任务与 rms_tasks 行</summary>
        public async Task CancelTaskRecordsAsync(BusinessTask task)
        {
            var model = Model(task);
            await rmsInstructions.DeleteInstructionsFinshTask(model).ConfigureAwait(false);
            await rmsTasks.DeleteRmsTask(model).ConfigureAwait(false);
        }
    }
}
