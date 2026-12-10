using Kean.Domain.Kernel.Commands;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// shk：内核人工命令处理程序：常规人工命令只在内核以 Active 挂载时执行（Off / Shadow 拒绝，Shadow 只观察）；SetCellGoods 在 Active / Shadow 均放行以同步内存有货态（经 Reason 传 "1"/"0"）。
    /// shk：按动作调内核人工入口（ManualAsync）、移车入口（SubmitMoveAsync）、网关自恢复、派车执行器（CancelJob / ClearOrphan / 暂停派车）与货位有货同步；
    /// shk：结果写命令输出，每次（含被拒）写一条 wcs_user_op（写记录失败只记日志，不影响已执行的动作）【迁移方案§2.3.12 E-4】
    /// </summary>
    public sealed class KernelManualCommandHandler(
        ILogger<KernelManualCommandHandler> logger,  // 日志
        KernelHost host,                             // 内核持有者（单例）
        KernelOptions options,                       // Kernel 配置（场地号）
        IKernelUserOpLog userOps                     // 人工操作记录（wcs_user_op）
    ) : CommandHandler<KernelManualCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(KernelManualCommand command, CancellationToken cancellationToken)
        {
            var opId = Guid.NewGuid();
            var requested = DateTime.UtcNow;
            (bool done, string message) r;
            try { r = await ExecuteAsync(command).ConfigureAwait(false); }
            catch (Exception ex) { r = (false, $"执行失败：{ex.GetBaseException().Message}"); }
            Output(nameof(command.Done), r.done);
            Output(nameof(command.Message), r.message);
            Output(nameof(command.OperationId), opId);
            logger.LogInformation(DomainParameter.LogEventId, "内核人工命令 {Action}（车 {Vehicle}、格 {Cell}、作业 {Job}，操作人 {Operator}）：{Result} {Message}",
                command.Action, command.Vehicle, command.Cell, command.JobId, command.Operator, r.done ? "已执行" : "被拒", r.message);
            try
            {
                var (targetType, targetId) = command.Action switch
                {
                    KernelManualAction.QuarantineCell or KernelManualAction.ReleaseCell or KernelManualAction.SetCellGoods => ("cell", command.Cell ?? ""),
                    KernelManualAction.CancelJob => ("job", command.JobId ?? ""),
                    KernelManualAction.PauseDispatch or KernelManualAction.ResumeDispatch => ("site", options.SiteId),
                    _ => ("vehicle", command.Vehicle?.ToString() ?? ""),
                };
                string evidence = JsonSerializer.Serialize(new
                {
                    action = command.Action.ToString(), vehicle = command.Vehicle, cell = command.Cell, jobId = command.JobId, backMm = command.BackMm,
                    immediate = command.Immediate, done = r.done, message = r.message,
                });
                await userOps.AppendAsync(new KernelUserOp(opId, options.SiteId, command.Action.ToString(), targetType, targetId,
                    string.IsNullOrWhiteSpace(command.Operator) ? "unknown" : command.Operator, command.Reason ?? "", evidence, r.done ? "Done" : "Rejected", requested)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(DomainParameter.LogEventId, ex, "写人工操作记录 wcs_user_op 失败（动作已按结果执行）。");
            }
        }

        /// <summary>shk：按动作执行；返回（是否执行, 说明）【迁移方案§2.3.12 E-4】</summary>
        private async Task<(bool, string)> ExecuteAsync(KernelManualCommand c)
        {
            var s = host.Session;
            if (s == null) return (false, "内核未运行");
            if (s.Mode != KernelMode.Active && c.Action != KernelManualAction.SetCellGoods)
                return (false, $"内核为 {s.Mode} 模式（只观察），不接受人工命令");
            var rt = s.Runtime;
            string op = string.IsNullOrWhiteSpace(c.Operator) ? "unknown" : c.Operator;
            string reason = string.IsNullOrWhiteSpace(c.Reason) ? $"人工 {c.Action}（{op}）" : c.Reason!;

            bool needVehicle = c.Action is not (KernelManualAction.QuarantineCell or KernelManualAction.ReleaseCell or KernelManualAction.SetCellGoods
                or KernelManualAction.CancelJob or KernelManualAction.PauseDispatch or KernelManualAction.ResumeDispatch);
            VehicleView? v = null;
            if (needVehicle)
            {
                if (c.Vehicle is not int id) return (false, "车号不允许空");
                v = rt.Query().Vehicles.FirstOrDefault(x => x.RmsId == id);
                if (v == null) return (false, $"车 {id} 未在内核登记");
            }
            int rms = c.Vehicle ?? 0;

            switch (c.Action)
            {
                case KernelManualAction.Disable:
                    return Result(await rt.ManualAsync(new ManualCommand.EnterMaintenance(rms, reason, op)).ConfigureAwait(false));
                case KernelManualAction.Enable:
                    if (v!.State is not (VehicleState.Fault or VehicleState.Maintenance)) return (true, $"车 {rms} 当前 {v.State}，无需启用");
                    return Result(await rt.ManualAsync(new ManualCommand.ExitMaintenance(rms, op)).ConfigureAwait(false));
                case KernelManualAction.Reset:
                {
                    var a = await rt.ManualAsync(new ManualCommand.ResumeRequest(rms)).ConfigureAwait(false);
                    if (!a.Accepted) return Result(a);
                    if (v!.State is not (VehicleState.Fault or VehicleState.Maintenance)) return (true, "已恢复请求（清待人工）");
                    var b = await rt.ManualAsync(new ManualCommand.ExitMaintenance(rms, op)).ConfigureAwait(false);
                    return b.Accepted ? (true, "已恢复请求并退出维护（车转定位中，报位自洽后恢复调度）") : Result(b);
                }
                case KernelManualAction.CancelRoute:
                    return Result(await rt.ManualAsync(new ManualCommand.CancelRoute(rms, c.Immediate ? CancelMode.Immediate : CancelMode.FinishCurrentSegment)).ConfigureAwait(false));
                case KernelManualAction.SelfRecover:
                    if (c.BackMm is not int mm || mm <= 0) return (false, "自恢复须人工填写回退距离（毫米，大于 0）");
                    await s.Gateway.SendSelfRecoverAsync(rms, mm).ConfigureAwait(false);
                    return (true, $"已下发自恢复（回退 {mm} mm）");
                case KernelManualAction.QuarantineCell:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return (false, why);
                    return Result(await rt.ManualAsync(new ManualCommand.QuarantineCell(cell, reason)).ConfigureAwait(false));
                }
                case KernelManualAction.ReleaseCell:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return (false, why);
                    return Result(await rt.ManualAsync(new ManualCommand.ReleaseQuarantine(cell)).ConfigureAwait(false));
                }
                case KernelManualAction.RegisterPosition:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return (false, why);
                    return Result(await rt.ManualAsync(new ManualCommand.RegisterPosition(rms, cell, op)).ConfigureAwait(false));
                }
                case KernelManualAction.Move:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return (false, why);
                    // shk：车有作业认领时不许人工移车（先取消作业），避免与派车执行器抢车
                    var claimed = s.Jobs?.All().FirstOrDefault(j => j.ClaimedBy == rms && InMemoryJobStore.IsActive(j.Status));
                    if (claimed != null) return (false, $"车 {rms} 有作业 {claimed.JobId}（{claimed.Status}），请先取消作业再移车");
                    var m = await rt.SubmitMoveAsync(rms, cell, requestId: $"MAN-{rms}-{Guid.NewGuid():N}").ConfigureAwait(false);
                    if (!m.Accepted) return (false, $"内核拒绝移车：{m.FailReason} {m.Message}".Trim());
                    return (true, m.Queued ? $"已受理（排队中）：{m.Message}" : $"已下发移车到 {c.Cell}");
                }
                case KernelManualAction.CancelJob:
                {
                    if (s.Coordinator == null) return (false, "派车执行器未运行");
                    if (string.IsNullOrWhiteSpace(c.JobId)) return (false, "作业号不允许空");
                    var res = s.Coordinator.CancelJob(c.JobId!, s.NowTick, false, reason);
                    return (res.State != CancelJobState.Rejected, $"{res.State}：{res.Reason}");
                }
                case KernelManualAction.ClearOrphan:
                    if (s.Coordinator == null) return (false, "派车执行器未运行");
                    s.Coordinator.ClearOrphan(rms);
                    return (true, $"已清除车 {rms} 的孤儿标记");
                case KernelManualAction.PauseDispatch:
                case KernelManualAction.ResumeDispatch:
                    if (s.Coordinator == null) return (false, "派车执行器未运行");
                    s.Coordinator.DispatchPaused = c.Action == KernelManualAction.PauseDispatch;
                    return (true, s.Coordinator.DispatchPaused ? "已暂停派新作业（在途作业照常完成）" : "已恢复派新作业");
                case KernelManualAction.SetCellGoods:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return (false, why);
                    string raw = (c.Reason ?? "").Trim();
                    bool hasGoods;
                    if (raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase)) hasGoods = true;
                    else if (raw == "0" || raw.Equals("false", StringComparison.OrdinalIgnoreCase)) hasGoods = false;
                    else return (false, $"无效的有货状态值 {c.Reason}");
                    await rt.SetGoodsStateAsync(cell, hasGoods).ConfigureAwait(false);
                    return (true, $"已同步格 {c.Cell} 有货状态为 {(hasGoods ? "有货" : "无货")}");
                }
                default:
                    return (false, $"不支持的人工动作 {c.Action}");
            }
        }

        private static (bool, string) Result(ManualResult r) => (r.Accepted, string.IsNullOrWhiteSpace(r.Message) ? r.Outcome.ToString() : r.Message);

        /// <summary>shk：格码 → 全局格号（不在已发布地图上的格码拒绝）</summary>
        private static bool TryCell(KernelSession s, string? code, out int cell, out string why)
        {
            cell = -1;
            why = "";
            if (string.IsNullOrWhiteSpace(code)) { why = "格码不允许空"; return false; }
            if (!s.Publication.Codes.TryGetCell(code, out cell)) { why = $"格码 {code} 不在已发布地图上"; return false; }
            return true;
        }
    }
}
