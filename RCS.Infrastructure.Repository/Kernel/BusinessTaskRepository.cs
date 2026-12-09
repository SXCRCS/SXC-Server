using Dapper;
using Kean.Domain;
using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Shared;
using Kean.Infrastructure.Database.Repository.Default;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Repository.Kernel
{
    /// <summary>
    /// shk：业务桥接的业务表仓储（IBusinessTaskRepository，线 E-3）：rms_tasks 的扫描 / 入池回写 / 进度回写用 Dapper 条件 SQL（job_id 为新列，旧仓储没有对应方法）；
    /// shk：货位、rms_instructions、T_DEVICE_TASK、WMS（IO_CONTROL）全部复用旧仓储与 IInterfaceService.SyncOutput（不新写 WMS SQL），回写语义与旧 AutoFinishRmsinstructions /
    /// shk：AutoFinishRmsTask / DealTaskWithStatus_Cancel 的业务部分一致。单例：每个方法开一个作用域 + 工作单元（旧仓储是 Scoped），无异常且无失败通知才提交，否则回滚并抛出（桥接下一轮重试）【迁移方案§2.3.12 E-3】
    /// </summary>
    public sealed class BusinessTaskRepository(IServiceScopeFactory scopes) : IBusinessTaskRepository
    {
        /// <summary>shk：rms_tasks 扫描行（列名与表一致）</summary>
        private sealed class Row
        {
            public long Task_no { get; set; }
            public long? Relative_task_no { get; set; }
            public int? task_kind { get; set; }
            public int? status { get; set; }
            public string Start_cell { get; set; }
            public string End_Cell { get; set; }
            public string pallet_barcode { get; set; }
            public int? task_level { get; set; }
            public DateTime? create_time { get; set; }
            public int? Rms_Id { get; set; }
            public string job_id { get; set; }
        }

        /// <summary>shk：在一个作用域 + 工作单元里执行；出现失败通知（如 WMS 接口失败经 commandBus.Notify）视同失败：回滚并抛出【迁移方案§2.3.12 E-3】</summary>
        private async Task<T> Unit<T>(Func<IServiceProvider, Task<T>> body)
        {
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var unitOfWork = sp.GetRequiredService<IUnitOfWork>();
            var notification = sp.GetRequiredService<INotification>();
            using (unitOfWork.Enter())
            {
                var r = await body(sp).ConfigureAwait(false);
                if (notification.Count > 0)
                    throw new InvalidOperationException("业务回写失败（已回滚）：" + string.Join("；", notification.Select(n => $"{n.ErrorCode} {n.ErrorMessage}")));
                unitOfWork.Exit();
                return r;
            }
        }

        private Task Unit(Func<IServiceProvider, Task> body) => Unit<bool>(async sp => { await body(sp).ConfigureAwait(false); return true; });

        /// <summary>shk：旧仓储用的任务模型（按 Task_no 删行 / 删小任务只用到 Task_no）</summary>
        private static RMSTasks Model(BusinessTask t) => new() { Task_no = t.TaskNo, Relative_task_no = t.RelativeTaskNo, Rms_Id = t.RmsId, Rms_no = t.RmsId, task_kind = t.TaskKind };

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IBusinessTaskRepository.ScanAsync 方法
         */
        public Task<IReadOnlyList<BusinessTask>> ScanAsync() => Unit<IReadOnlyList<BusinessTask>>(async sp =>
        {
            var ctx = sp.GetRequiredService<IDefaultDb>().Context;
            var rows = await ctx.Connection.QueryAsync<Row>(
                "SELECT Task_no, Relative_task_no, task_kind, status, Start_cell, End_Cell, pallet_barcode, task_level, create_time, Rms_Id, job_id FROM dbo.rms_tasks",
                transaction: ctx.Transaction).ConfigureAwait(false);
            return rows.Select(r => new BusinessTask(r.Task_no, r.Relative_task_no ?? -1, r.task_kind ?? -1, r.status ?? 0, r.Start_cell?.Trim(), r.End_Cell?.Trim(),
                r.pallet_barcode, r.task_level ?? 0, r.create_time, r.Rms_Id ?? 0, string.IsNullOrWhiteSpace(r.job_id) ? null : r.job_id.Trim())).ToList();
        });

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IBusinessTaskRepository.BindJobAsync 方法
         */
        public Task<bool> BindJobAsync(long taskNo, string jobId) => Unit<bool>(async sp =>
        {
            var ctx = sp.GetRequiredService<IDefaultDb>().Context;
            int n = await ctx.Connection.ExecuteAsync("UPDATE dbo.rms_tasks SET job_id = @j, update_time = GETDATE() WHERE Task_no = @t AND job_id IS NULL",
                new { j = jobId, t = taskNo }, ctx.Transaction).ConfigureAwait(false);
            return n > 0;
        });

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IBusinessTaskRepository.UpdateProgressAsync 方法
         */
        public Task UpdateProgressAsync(long taskNo, int status, int rmsId) => Unit(async sp =>
        {
            // shk：status = 0（回池）清车号，与旧改车后 Rms_Id = 0 一致；只在有变化时写（不刷 update_time）
            var ctx = sp.GetRequiredService<IDefaultDb>().Context;
            await ctx.Connection.ExecuteAsync(
                "UPDATE dbo.rms_tasks SET status = @s, Rms_Id = @r, Rms_no = @r, update_time = GETDATE() WHERE Task_no = @t AND (ISNULL(status, -1) <> @s OR ISNULL(Rms_Id, -1) <> @r OR ISNULL(Rms_no, -1) <> @r)",
                new { s = status, r = rmsId, t = taskNo }, ctx.Transaction).ConfigureAwait(false);
        });

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IBusinessTaskRepository.PickedUpAsync 方法
         */
        public Task PickedUpAsync(BusinessTask task) => Unit(async sp =>
        {
            // shk：同旧 AutoFinishRmsinstructions 取货分支：母轨 / 站台逻辑货位（cell_type 10 + double_fork 1，非入库、有 WMS 格码）恢复其逻辑库位 is_delete = false；其余起点 cell_status = 0 并推前端
            var cells = sp.GetRequiredService<ICellCommonRepository>();
            var start = await cells.GetCellFromZXY(task.StartCell).ConfigureAwait(false);
            if (start == null) return;
            if (start.cell_type == 10 && start.double_fork == 1 && task.TaskKind != 1 && !string.IsNullOrEmpty(start.cell_code_wms))
            {
                var logic = await cells.SelectCellByCellWMS(start.cell_code_wms).ConfigureAwait(false);
                if (logic?.cell_code != null) await cells.UpdateCellIsDelete(logic.cell_code, false).ConfigureAwait(false);
            }
            else
            {
                await cells.UpdateCellStatusandRunStatus(start.cell_code, "0", "0").ConfigureAwait(false);
                await Broadcast(sp, start.cell_code, 0).ConfigureAwait(false);
            }
        });

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IBusinessTaskRepository.DroppedAsync 方法
         */
        public Task DroppedAsync(BusinessTask task) => Unit(async sp =>
        {
            // shk：同旧放货分支：母轨 / 站台（出库 / 移库到 cell_type 10 + double_fork 1 且有 WMS 格码）置 is_delete = true；其余终点 cell_status = 1、推前端、写条码（仅普通货位）
            var cells = sp.GetRequiredService<ICellCommonRepository>();
            var end = await cells.GetCellFromZXY(task.EndCell).ConfigureAwait(false);
            if (end != null)
            {
                if (end.cell_type == 10 && end.double_fork == 1 && (task.TaskKind == 2 || task.TaskKind == 3) && !string.IsNullOrEmpty(end.cell_code_wms))
                    await cells.UpdateCellIsDelete(end.cell_code, true).ConfigureAwait(false);
                else
                {
                    await cells.UpdateCellStatusandRunStatus(end.cell_code, "1", "0").ConfigureAwait(false);
                    await Broadcast(sp, end.cell_code, 1).ConfigureAwait(false);
                    await cells.UpdateBarcode(end.cell_code, task.Barcode).ConfigureAwait(false);
                }
            }
            // shk：通知 WMS 车完成（IntermediateDbClient.VehicleCompleteTask → IO_CONTROL.CONTROL_STATUS = 12），条件同旧代码 Relative_task_no > 0；失败经通知回滚并抛出
            if (task.RelativeTaskNo > 0)
                await sp.GetRequiredService<IInterfaceService>().SyncOutput("WMS", "VehicleComplete", task.RelativeTaskNo.ToString(), null, null).ConfigureAwait(false);
        });

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IBusinessTaskRepository.FinishAsync 方法
         */
        public Task FinishAsync(BusinessTask task, int rmsId) => Unit(async sp =>
        {
            // shk：同旧 AutoFinishRmsTask：删小任务、删 rms_tasks 行（E-Q7 物理删除）；WMS 下发的任务（Relative_task_no != -1）推进 T_DEVICE_TASK 并 UpdateVehicle。换层（task_kind 5）不进内核，无需写 Flag5
            var model = Model(task);
            await sp.GetRequiredService<IRmsInstructionsRepository>().CompleteInstructionsTask(model).ConfigureAwait(false);
            await sp.GetRequiredService<IRMSTaskRepository>().DeleteRmsTask(model).ConfigureAwait(false);
            if (task.RelativeTaskNo == -1) return;
            var instructions = sp.GetRequiredService<IInstructionRepository>();
            var group = await instructions.GetInstructions((nameof(Instruction.Task), Convert.ToInt32(task.RelativeTaskNo))).ConfigureAwait(false);
            var cur = await instructions.GetInstruction((nameof(Instruction.Number), Convert.ToInt32(task.TaskNo))).ConfigureAwait(false);
            if (group != null && cur != null)
            {
                await instructions.UpdateState(cur.Id, InstructionState.Completed).ConfigureAwait(false);
                if (cur.Task > 0 && cur.Route > 0
                    && !(await instructions.GetInstructions((nameof(Instruction.Task), cur.Task)).ConfigureAwait(false))
                        .Any(i => i.Id != cur.Id && i.Route == cur.Route && i.State != InstructionState.Completed))
                    await sp.GetRequiredService<IDeviceRepository>().LoadRoute(cur.Route, -1).ConfigureAwait(false);   // shk：组内覆盖该路径的指令都完成，降路径负载
                var next = group.FirstOrDefault(i => i.Index == cur.Index + 1);
                if (next != null) await instructions.UpdateState(next.Id, InstructionState.Ready).ConfigureAwait(false);
            }
            // shk：IO_CONTROL.CONTROL_REMARK = 车号（旧接口约定：任务完成时告知 WMS 哪台车干的活）
            await sp.GetRequiredService<IInterfaceService>().SyncOutput("WCS", "UpdateVehicle", rmsId.ToString(), task.RelativeTaskNo.ToString(), null).ConfigureAwait(false);
        });

        /*
         * 实现 Kean.Domain.Kernel.Repositories.IBusinessTaskRepository.CancelledAsync 方法
         */
        public Task CancelledAsync(BusinessTask task) => Unit(async sp =>
        {
            // shk：同旧 DealTaskWithStatus_Cancel：删小任务、删 rms_tasks 行；不回写 T_DEVICE_TASK / IO_CONTROL（旧行为如此，界面删除指令组时由 ManualDelete 自己回 WMS 取消）
            var model = Model(task);
            await sp.GetRequiredService<IRmsInstructionsRepository>().DeleteInstructionsFinshTask(model).ConfigureAwait(false);
            await sp.GetRequiredService<IRMSTaskRepository>().DeleteRmsTask(model).ConfigureAwait(false);
        });

        /// <summary>shk：推前端货位状态（同旧代码：loaded 0 / 1，state offline）；推送失败不影响回写</summary>
        private static async Task Broadcast(IServiceProvider sp, string cellCode, int loaded)
        {
            if (string.IsNullOrEmpty(cellCode) || sp.GetService<ISocketConnection>() is not { } socket) return;
            try { await socket.Broadcast(cellCode, new JObject { ["loaded"] = loaded, ["state"] = "offline" }).ConfigureAwait(false); }
            catch { }
        }
    }
}
