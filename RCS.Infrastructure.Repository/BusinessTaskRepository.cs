using AutoMapper;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Models;
using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using Kean.Infrastructure.Database.Repository.Wms;
using Kean.Infrastructure.Database.Repository.Wms.Entities;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository
{
    /// <summary>
    /// 业务任务表仓库（不管理事务提交，不夹带推送副作用）
    /// </summary>
    public class BusinessTaskRepository(
        IMapper mapper,     // 模型映射
        IDefaultDb database, // 默认数据库
        IWmsDb wms,         // WMS 中间库（IO_CONTROL）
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

        /// <summary>业务单这一行的主键和进度，这几列任务号索引里都有，只读自己这一行。改的时候都按主键：按任务号改，表小时会整表扫一遍，别的单的行被锁住就得跟着等</summary>
        private async Task<rms_tasks> RowAsync(long taskNo)
        {
            var r = await database.From<rms_tasks>().Where(t => t.Task_no == taskNo).Single(t => new { t.Task_id, t.status, t.Rms_Id, t.Rms_no, t.start_time }).ConfigureAwait(false);
            return r == null ? null : new() { Task_id = r.Task_id, status = r.status ?? 0, Rms_Id = r.Rms_Id, Rms_no = r.Rms_no, start_time = r.start_time };
        }

        /// <summary>条件绑定作业号（仅 job_id 为空时写入）</summary>
        public async Task<bool> TryBindJobAsync(long taskNo, string jobId, DateTime updateTime)
        {
            if (await RowAsync(taskNo).ConfigureAwait(false) is not { Task_id: var id }) return false;
            int n = await database.From<rms_tasks>()
                .Where(t => t.Task_id == id && t.job_id == null)
                .Update(new { job_id = jobId, update_time = updateTime })
                .ConfigureAwait(false);
            return n > 0;
        }

        /// <summary>仅当状态或车号变化时更新进度（避免无意义刷新 update_time）；不覆盖业务刚写入的取消（900）/ 改车（600），只有改车处理完清回 0 时可以替换 600</summary>
        public async Task UpdateProgressIfChangedAsync(long taskNo, int status, int rmsId, DateTime updateTime)
        {
            var cur = await RowAsync(taskNo).ConfigureAwait(false);
            if (cur == null || (cur.status == status && cur.Rms_Id == rmsId && cur.Rms_no == rmsId))
            {
                return;
            }

            // 条件写在 UPDATE 里：上面读完之后业务才写入的取消 / 改车也不会被盖掉，留给下一轮扫描处理
            int replaceable = status == 0 ? 600 : 0;
            long id = cur.Task_id;
            await database.From<rms_tasks>()
                .Where(t => t.Task_id == id && (t.status < 600 || t.status == replaceable))
                .Update(new { status, Rms_Id = rmsId, Rms_no = rmsId, update_time = updateTime })
                .ConfigureAwait(false);
        }

        /// <summary>业务行还在、还没写过开始时间</summary>
        public async Task<bool> IsNotStartedAsync(long taskNo) => await RowAsync(taskNo).ConfigureAwait(false) is { start_time: null };

        /// <summary>写开始时间：只在 start_time 还空着时写，每张任务只生效一次</summary>
        public async Task<bool> TryMarkStartedAsync(long taskNo, DateTime startTime)
        {
            if (await RowAsync(taskNo).ConfigureAwait(false) is not { Task_id: var id }) return false;
            int n = await database.From<rms_tasks>()
                .Where(t => t.Task_id == id && t.start_time == null)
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

        /// <summary>完成任务：归档到 rms_tasks_his，删除小任务与 rms_tasks 行，并推进关联设备指令状态与路径负载。指令组先读好再开始写：写了再去扫表，两张单同时收尾会互相等锁</summary>
        public async Task CompleteTaskAndAdvanceInstructionsAsync(BusinessTask task)
        {
            var model = Model(task);
            var group = task.RelativeTaskNo == -1 ? [] : await GroupAsync(task).ConfigureAwait(false);
            await rmsTasksHis.ArchiveRmsTask(task.TaskNo, DateTime.Now, 999).ConfigureAwait(false);
            await rmsInstructions.CompleteInstructionsTask(model).ConfigureAwait(false);
            await rmsTasks.DeleteRmsTask(model).ConfigureAwait(false);

            var cur = group.FirstOrDefault(i => i.Number == task.TaskNo);
            if (cur != null)
            {
                await instructions.UpdateState(cur.Id, InstructionState.Completed).ConfigureAwait(false);
                if (cur.Task > 0 && cur.Route > 0
                    && !group.Any(i => i.Id != cur.Id && i.Route == cur.Route && i.State != InstructionState.Completed))
                {
                    await devices.LoadRoute(cur.Route, -1).ConfigureAwait(false);
                }

                var next = group.Where(i => i.Index > cur.Index).MinBy(i => i.Index);   // 中间的段可能已取消，序号不一定连续
                if (next != null)
                {
                    await instructions.UpdateState(next.Id, InstructionState.Ready).ConfigureAwait(false);
                }
            }
        }

        public async Task<List<OpenControl>> GetOpenControlsAsync()
        {
            var rows = await wms.From<IO_CONTROL>()
                .Where(c => c.CONTROL_STATUS < 12)
                .Select()
                .ConfigureAwait(false);
            return rows.Select(c => new OpenControl(c.CONTROL_ID, c.STOCK_BARCODE, c.START_DEVICE_CODE?.Trim(), c.END_DEVICE_CODE?.Trim())).ToList();
        }

        public async Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items)
        {
            foreach (var (taskNo, remark) in items ?? [])
            {
                if (await RowAsync(taskNo).ConfigureAwait(false) is { Task_id: var id })
                    await database.From<rms_tasks>().Where(t => t.Task_id == id).Update(new { remark }).ConfigureAwait(false);
            }
        }

        public async Task ChangeEndAsync(BusinessTask task, string endCell)
        {
            var cell = await EndCellAsync(endCell).ConfigureAwait(false);
            if (await RowAsync(task.TaskNo).ConfigureAwait(false) is { Task_id: var id })
                await database.From<rms_tasks>()
                    .Where(t => t.Task_id == id)
                    .Update(new { End_Cell = cell.cell_code, End_Device = cell.lane_way, End_Z = cell.f_z, update_time = DateTime.Now })
                    .ConfigureAwait(false);
        }

        public async Task ChangeControlEndAsync(BusinessTask task, string endCell)
        {
            if (task.RelativeTaskNo <= 0) return;
            var cell = await EndCellAsync(endCell).ConfigureAwait(false);
            int controlId = Convert.ToInt32(task.RelativeTaskNo);
            await wms.From<IO_CONTROL>().Where(c => c.CONTROL_ID == controlId).Update(new { END_DEVICE_CODE = cell.cell_code }).ConfigureAwait(false);
        }

        private async Task<WCSCELL> EndCellAsync(string code) => await cells.GetCellFromZXY(code).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"WCS_CELL 中没有货位 {code}");

        /// <summary>取消任务：删除所在指令组，归档到 rms_tasks_his（900 取消，901 人工完成），删除小任务与 rms_tasks 行</summary>
        public async Task CancelTaskRecordsAsync(BusinessTask task)
        {
            var model = Model(task);
            // 要读的先读完再改别的表（原因同完成任务）。删指令前要记流程快照，快照从 rms_tasks 取作业号，所以先删指令组再删行
            var group = await OpenGroupAsync(task).ConfigureAwait(false);
            await rmsTasksHis.ArchiveRmsTask(task.TaskNo, DateTime.Now, task.Status == 901 ? 901 : 900).ConfigureAwait(false);
            await DeleteInstructionGroupAsync(group).ConfigureAwait(false);
            await rmsInstructions.DeleteInstructionsFinshTask(model).ConfigureAwait(false);
            await rmsTasks.DeleteRmsTask(model).ConfigureAwait(false);
        }

        public async Task<bool> HasOpenGroupAsync(BusinessTask task) => (await OpenGroupAsync(task).ConfigureAwait(false)).Count > 0;

        private async Task<List<Instruction>> GroupAsync(BusinessTask task) =>
            (await instructions.GetInstructions((nameof(Instruction.Task), Convert.ToInt32(task.RelativeTaskNo))).ConfigureAwait(false)).ToList();

        /// <summary>
        /// 任务所在的指令组。四向车指令已不在或已完成时返回空：那是人工删除 / 完成指令触发的取消，指令组已由人工处理，后续指令可能还要执行
        /// </summary>
        private async Task<List<Instruction>> OpenGroupAsync(BusinessTask task)
        {
            if (task.RelativeTaskNo <= 0) return [];
            var group = await GroupAsync(task).ConfigureAwait(false);
            return group.Any(i => i.Number == task.TaskNo && i.Type == InstructionType.LanewayVirtual && i.State != InstructionState.Completed) ? group : [];
        }

        /// <summary>删除任务所在的指令组，解锁设备、降低路径负载</summary>
        private async Task DeleteInstructionGroupAsync(List<Instruction> group)
        {
            if (group.Count == 0) return;
            await instructions.DeleteInstruction([.. group.Select(i => i.Id)]).ConfigureAwait(false);
            foreach (var items in group.GroupBy(i => i.OriginalDevice))
            {
                await devices.UnlockDevice(items.Key, [.. items.Select(i => i.Id)]).ConfigureAwait(false);
            }
            // 指令都已完成的路径，完成时已经减过负载
            foreach (int route in group.Where(i => i.Route > 0 && i.State != InstructionState.Completed).Select(i => i.Route).Distinct())
            {
                await devices.LoadRoute(route, -1).ConfigureAwait(false);
            }
        }
    }
}
