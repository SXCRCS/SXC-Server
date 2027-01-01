using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// 内核人工命令处理程序：常规人工命令只在内核以 Active 挂载时执行（Off / Shadow 拒绝，Shadow 只观察）；SetCellGoods 在 Active / Shadow 均放行以同步内存有货态（经 Reason 传 "1"/"0"）。
    /// 按动作调内核人工入口（ManualAsync）、移车入口（SubmitMoveAsync）、网关自恢复、派车执行器（CancelJob / ClearOrphan / 暂停派车）与货位有货同步；
    /// 结果写命令输出，预期内拒绝走 commandBus.Notify，每次（含被拒）写一条 wcs_user_op（写记录失败只记日志，不影响已执行的动作）
    /// </summary>
    public sealed class KernelManualCommandHandler(
        ILogger<KernelManualCommandHandler> logger,  // 日志
        ICommandBus commandBus,                      // 命令总线
        KernelHost host,                             // 内核持有者（单例）
        KernelOptions options,                       // Kernel 配置（场地号）
        IKernelUserOpLog userOps,                    // 人工操作记录（wcs_user_op）
        IBusinessTaskPort business,                  // 货位有货状态回写（人工取 / 放货）
        IBackgroundWorkUnit<IKernelRuntimeRepository> runtimeRepo   // 暂停派车落库
    ) : CommandHandler<KernelManualCommand>
    {
        private readonly record struct ManualOutcome(
            bool Done,
            string Message,
            string? Property = null,
            string? ErrorEnumCode = null,
            object? AttemptedValue = null,
            string? ErrorCodeName = null)
        {
            public static ManualOutcome Ok(string message) => new(true, message);

            public static ManualOutcome Reject(
                string property,
                string errorEnum,
                object? attempted,
                string message,
                string? errorCode = nameof(ErrorCode.Unprocessable)) =>
                new(false, message, property, errorEnum, attempted, errorCode);
        }

        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(KernelManualCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult is { IsValid: false })
            {
                await commandBus.Notify(command.ValidationResult, cancellationToken: cancellationToken).ConfigureAwait(false);
                return;
            }

            var opId = Guid.NewGuid();
            var requested = DateTime.UtcNow;
            ManualOutcome r;
            try { r = await ExecuteAsync(command).ConfigureAwait(false); }
            catch (Exception ex)   // 库慢、连不上、车没连着：告诉点的人原因，照常记操作
            {
                logger.LogError(DomainParameter.LogEventId, ex, "内核人工命令 {Action} 执行出错。", command.Action);
                string why = $"执行出错：{ex.GetBaseException().Message}；请核对现在的状态，再决定要不要重试";
                r = ManualOutcome.Reject(nameof(command.Action), ErrorEnum.内核拒绝, why, why);
            }
            Output(nameof(command.Done), r.Done);
            Output(nameof(command.Message), r.Message);
            Output(nameof(command.OperationId), opId);
            logger.LogInformation(DomainParameter.LogEventId, "内核人工命令 {Action}（车 {Vehicle}、格 {Cell}、层 {Layer}、作业 {Job}，操作人 {Operator}）：{Result} {Message}",
                command.Action, command.Vehicle, command.Cell, command.Layer, command.JobId, command.Operator, r.Done ? "已执行" : "被拒", r.Message);
            try
            {
                var (targetType, targetId) = command.Action switch
                {
                    KernelManualAction.QuarantineCell or KernelManualAction.ReleaseCell or KernelManualAction.SetCellGoods
                        or KernelManualAction.DisableCharger or KernelManualAction.EnableCharger => ("cell", command.Cell ?? ""),
                    KernelManualAction.DisableLift or KernelManualAction.EnableLift => ("device", command.Cell ?? ""),
                    KernelManualAction.CancelJob or KernelManualAction.ResendJob or KernelManualAction.UnbindJob or KernelManualAction.RebindJob or KernelManualAction.ChangeEnd => ("job", command.JobId ?? ""),
                    KernelManualAction.PauseDispatch or KernelManualAction.ResumeDispatch => ("site", options.SiteId),
                    _ => ("vehicle", command.Vehicle?.ToString() ?? ""),
                };
                string evidence = JsonSerializer.Serialize(new
                {
                    action = command.Action.ToString(), vehicle = command.Vehicle, cell = command.Cell, layer = command.Layer, jobId = command.JobId, loaded = command.Loaded, backMm = command.BackMm,
                    immediate = command.Immediate, done = r.Done, message = r.Message,
                });
                await userOps.AppendAsync(new KernelUserOp(opId, options.SiteId, command.Action.ToString(), targetType, targetId,
                    string.IsNullOrWhiteSpace(command.Operator) ? "unknown" : command.Operator, command.Reason ?? "", evidence, r.Done ? "Done" : "Rejected", requested)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(DomainParameter.LogEventId, ex, "写人工操作记录 wcs_user_op 失败（动作已按结果执行）。");
            }

            if (!r.Done)
            {
                await commandBus.Notify(r.Property!, r.ErrorEnumCode!, r.AttemptedValue, r.ErrorCodeName,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>按动作执行；返回执行结果（含拒绝时的 Notify 元数据）</summary>
        private async Task<ManualOutcome> ExecuteAsync(KernelManualCommand c)
        {
            var s = host.Session;
            if (s == null)
                return ManualOutcome.Reject(nameof(KernelManualCommand), ErrorEnum.内核未启动, c.Action, "内核未运行", nameof(ErrorCode.Precondition));
            if (s.Mode != KernelMode.Active && c.Action != KernelManualAction.SetCellGoods)
                return ManualOutcome.Reject(nameof(c.Action), ErrorEnum.内核模式不允许, $"{s.Mode}：{c.Action}",
                    $"内核为 {s.Mode} 模式（只观察），不接受人工命令", nameof(ErrorCode.Precondition));
            var rt = s.Runtime;
            string op = string.IsNullOrWhiteSpace(c.Operator) ? "unknown" : c.Operator;
            string reason = string.IsNullOrWhiteSpace(c.Reason) ? $"人工 {c.Action}（{op}）" : c.Reason!;

            bool needVehicle = c.Action is not (KernelManualAction.QuarantineCell or KernelManualAction.ReleaseCell or KernelManualAction.SetCellGoods
                or KernelManualAction.CancelJob or KernelManualAction.PauseDispatch or KernelManualAction.ResumeDispatch
                or KernelManualAction.ResendJob or KernelManualAction.UnbindJob or KernelManualAction.RebindJob
                or KernelManualAction.ChangeEnd or KernelManualAction.RegisterAllPositions or KernelManualAction.DisableCharger or KernelManualAction.EnableCharger
                or KernelManualAction.DisableLift or KernelManualAction.EnableLift);
            VehicleView? v = null;
            if (needVehicle)
            {
                if (c.Vehicle is not int id)
                    return ManualOutcome.Reject(nameof(c.Vehicle), ErrorEnum.车辆不允许空, c.Vehicle, "车号不允许空");
                v = (await rt.QueryAsync().ConfigureAwait(false)).Vehicles.FirstOrDefault(x => x.RmsId == id);
                if (v == null)
                    return ManualOutcome.Reject(nameof(c.Vehicle), ErrorEnum.车辆未登记, id, $"车 {id} 未在内核登记", nameof(ErrorCode.Gone));
            }
            int rms = c.Vehicle ?? 0;
            if (c.Action is KernelManualAction.Move or KernelManualAction.MoveToLayer or KernelManualAction.CancelRoute or KernelManualAction.SelfRecover or KernelManualAction.RegisterPosition && Serving(s, rms))
            {
                string why = $"车 {rms} 正在原地取放货，请等它做完再操作";
                return ManualOutcome.Reject(nameof(c.Vehicle), ErrorEnum.内核拒绝, why, why, nameof(ErrorCode.Conflict));
            }

            switch (c.Action)
            {
                case KernelManualAction.Disable:
                    return Result(await rt.ManualAsync(new ManualCommand.EnterMaintenance(rms, reason, op)).ConfigureAwait(false), nameof(c.Vehicle), rms);
                case KernelManualAction.Enable:
                    if (v!.State is not (VehicleState.Fault or VehicleState.Maintenance))
                        return ManualOutcome.Ok($"车 {rms} 当前 {v.State}，无需启用");
                    return Result(await rt.ManualAsync(new ManualCommand.ExitMaintenance(rms, op)).ConfigureAwait(false), nameof(c.Vehicle), rms);
                case KernelManualAction.Reset:
                {
                    var a = await rt.ManualAsync(new ManualCommand.ResumeRequest(rms)).ConfigureAwait(false);
                    if (!a.Accepted) return Result(a, nameof(c.Vehicle), rms);
                    if (v!.State is not (VehicleState.Fault or VehicleState.Maintenance))
                        return ManualOutcome.Ok("已恢复请求（清待人工）");
                    var b = await rt.ManualAsync(new ManualCommand.ExitMaintenance(rms, op)).ConfigureAwait(false);
                    return b.Accepted
                        ? ManualOutcome.Ok("已恢复请求并退出维护（车转定位中，报位自洽后恢复调度）")
                        : Result(b, nameof(c.Vehicle), rms);
                }
                case KernelManualAction.CancelRoute:
                    s.Gateway.MarkLiftByHand(rms);   // 先记下是人取消的，再取消
                    return Result(await rt.ManualAsync(new ManualCommand.CancelRoute(rms)).ConfigureAwait(false),
                        nameof(c.Vehicle), rms);
                case KernelManualAction.SelfRecover:
                    if (c.BackMm is not int mm || mm <= 0)
                        return ManualOutcome.Reject(nameof(c.BackMm), ErrorEnum.参数不合法, c.BackMm, "自恢复须人工填写回退距离（毫米，大于 0）");
                    await s.Gateway.SendSelfRecoverAsync(rms, mm).ConfigureAwait(false);
                    return ManualOutcome.Ok($"已下发自恢复（回退 {mm} mm）");
                case KernelManualAction.QuarantineCell:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return BadCell(c, why);
                    return Result(await rt.ManualAsync(new ManualCommand.QuarantineCell(cell, reason)).ConfigureAwait(false), nameof(c.Cell), c.Cell);
                }
                case KernelManualAction.ReleaseCell:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return BadCell(c, why);
                    return Result(await rt.ManualAsync(new ManualCommand.ReleaseQuarantine(cell)).ConfigureAwait(false), nameof(c.Cell), c.Cell);
                }
                case KernelManualAction.DisableCharger or KernelManualAction.EnableCharger:
                    return await SetChargerAsync(s, c, reason).ConfigureAwait(false);
                case KernelManualAction.DisableLift or KernelManualAction.EnableLift:
                    return await SetLiftAsync(s, c, reason).ConfigureAwait(false);
                case KernelManualAction.RegisterPosition:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return BadCell(c, why);
                    return Result(await rt.ManualAsync(new ManualCommand.RegisterPosition(rms, cell, op)).ConfigureAwait(false), nameof(c.Cell), c.Cell);
                }
                case KernelManualAction.RegisterAllPositions:
                {
                    var moving = (await rt.QueryAsync().ConfigureAwait(false)).Vehicles.Select(x => x.RmsId).Where(id => s.Gateway.View(id)?.Moving == true || Serving(s, id)).ToList();
                    var r = await rt.ManualAsync(new ManualCommand.RegisterAllPositions(op, moving)).ConfigureAwait(false);
                    // 内核说明里是全局格号 Cell{n}，换成格码给操作员看
                    string msg = System.Text.RegularExpressions.Regex.Replace(r.Message, @"Cell(\d+)",
                        m => s.Publication.Codes.CodeOf(int.Parse(m.Groups[1].Value)) ?? m.Value);
                    return r.Accepted ? ManualOutcome.Ok(msg) : ManualOutcome.Reject(nameof(c.Action), ErrorEnum.内核拒绝, msg, msg);
                }
                case KernelManualAction.Move:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why))
                    {
                        // 前端显示"目标格不存在 · 附带值"：格码非空时说明处理办法（地图只在内核启动时读 WCS_CELL）
                        object? attempted = string.IsNullOrWhiteSpace(c.Cell) ? c.Cell : $"{c.Cell}（WCS_CELL 中没有该格，补齐后需重启内核）";
                        return ManualOutcome.Reject(nameof(c.Cell), ErrorEnum.目标格不合法, attempted, why);
                    }
                    if (ClaimedReject(s, rms) is { } busy) return busy;
                    return await SubmitManualMoveAsync(rt, rms, cell, c.Cell!, nameof(c.Cell)).ConfigureAwait(false);
                }
                case KernelManualAction.MoveToLayer:
                    return await MoveToLayerAsync(s, c, v!).ConfigureAwait(false);
                case KernelManualAction.PickUp or KernelManualAction.DropOff:
                    return await ServiceByHandAsync(s, c, v!).ConfigureAwait(false);
                case KernelManualAction.CancelJob:
                    return await CancelJobAsync(s, c, op, reason).ConfigureAwait(false);
                case KernelManualAction.ResendJob or KernelManualAction.UnbindJob or KernelManualAction.RebindJob or KernelManualAction.ChangeEnd:
                {
                    if (s.Bridge == null)
                        return NoCoordinator(c);
                    if (string.IsNullOrWhiteSpace(c.JobId))
                        return ManualOutcome.Reject(nameof(c.JobId), ErrorEnum.请求号不允许空, c.JobId, "作业号不允许空");
                    var (done, message) = c.Action == KernelManualAction.ChangeEnd ? await s.Bridge.ChangeEndAsync(c.JobId!, c.Cell).ConfigureAwait(false) : await s.Bridge.ManualStepAsync(c.Action, c.JobId!, c.Loaded, c.Redispatch).ConfigureAwait(false);
                    return done ? ManualOutcome.Ok(message) : ManualOutcome.Reject(nameof(c.JobId), ErrorEnum.内核拒绝, $"{c.JobId}：{message}", message, nameof(ErrorCode.Conflict));
                }
                case KernelManualAction.GoCharge:
                case KernelManualAction.EndCharge:
                {
                    if (s.Coordinator == null)
                        return NoCoordinator(c);
                    var (done, message) = c.Action == KernelManualAction.GoCharge
                        ? await s.Coordinator.GoChargeAsync(rms).ConfigureAwait(false)
                        : await s.Coordinator.EndChargeAsync(rms, s.NowTick).ConfigureAwait(false);
                    return done ? ManualOutcome.Ok(message) : ManualOutcome.Reject(nameof(c.Vehicle), ErrorEnum.内核拒绝, message, message, nameof(ErrorCode.Conflict));
                }
                case KernelManualAction.ClearOrphan:
                    if (s.Coordinator == null)
                        return NoCoordinator(c);
                    s.Coordinator.ClearOrphan(rms);
                    return ManualOutcome.Ok($"已清除车 {rms} 的孤儿标记");
                case KernelManualAction.PauseDispatch:
                case KernelManualAction.ResumeDispatch:
                    if (s.Coordinator == null)
                        return NoCoordinator(c);
                    bool pause = c.Action == KernelManualAction.PauseDispatch;
                    await runtimeRepo.Execute(r => r.UpdatePausedAsync(options.SiteId, pause, pause ? reason : null)).ConfigureAwait(false);
                    s.Coordinator.DispatchPaused = pause;
                    return ManualOutcome.Ok(pause ? "已暂停派车：不派新单，自动充电和让位也停；在途作业照常完成，重启后仍保持暂停" : "已恢复派车");
                case KernelManualAction.SetCellGoods:
                {
                    if (!TryCell(s, c.Cell, out int cell, out var why)) return BadCell(c, why);
                    string raw = (c.Reason ?? "").Trim();
                    bool hasGoods;
                    if (raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase)) hasGoods = true;
                    else if (raw == "0" || raw.Equals("false", StringComparison.OrdinalIgnoreCase)) hasGoods = false;
                    else return ManualOutcome.Reject(nameof(c.Reason), ErrorEnum.参数不合法, c.Reason, $"无效的有货状态值 {c.Reason}");
                    await rt.SetGoodsStateAsync(cell, hasGoods).ConfigureAwait(false);
                    return ManualOutcome.Ok($"已同步格 {c.Cell} 有货状态为 {(hasGoods ? "有货" : "无货")}");
                }
                default:
                    return ManualOutcome.Reject(nameof(c.Action), ErrorEnum.参数不合法, c.Action, $"不支持的人工动作 {c.Action}");
            }
        }

        /// <summary>停用 / 启用充电位</summary>
        private async Task<ManualOutcome> SetChargerAsync(KernelSession s, KernelManualCommand c, string reason)
        {
            if (s.Chargers.FirstOrDefault(x => x.Code == c.Cell?.Trim()) is not { } charger)
                return ManualOutcome.Reject(nameof(c.Cell), ErrorEnum.目标格不合法, c.Cell, $"{c.Cell} 不是内核地图上的充电位");
            var res = Resource.ChargingPoint(charger.CellIdx);
            bool disabled = (await s.Runtime.QueryAsync().ConfigureAwait(false)).IsChargerDisabled(charger.CellIdx);
            if (c.Action == KernelManualAction.EnableCharger)
            {
                if (!disabled) return ManualOutcome.Ok($"充电位 {charger.Code} 没有停用，无需启用");
                var enabled = await s.Runtime.ManualAsync(new ManualCommand.ReleaseResourceQuarantine(res)).ConfigureAwait(false);
                return enabled.Accepted ? ManualOutcome.Ok($"已启用充电位 {charger.Code}") : Result(enabled, nameof(c.Cell), c.Cell);
            }
            if (disabled) return ManualOutcome.Ok($"充电位 {charger.Code} 已经是停用状态");
            if (s.Coordinator == null)
                return NoCoordinator(c);
            var disable = new ManualCommand.QuarantineResource(res, reason);
            var (result, lowSoc, redirected) = await s.Coordinator.DisableChargerAsync(charger, () => s.Runtime.StartManualAsync(disable), s.NowTick, reason).ConfigureAwait(false);
            if (result is not null) result = await s.Runtime.ManualSavedAsync(disable, result).ConfigureAwait(false);   // 放开派车锁再等写库
            if (lowSoc.Count > 0)
            {
                string why = $"车 {string.Join("、", lowSoc)} 正在去充电位 {charger.Code}，电量过低或未知，取消后会停在半路；请等它到桩后再停用";
                return ManualOutcome.Reject(nameof(c.Cell), ErrorEnum.内核拒绝, why, why, nameof(ErrorCode.Conflict));
            }
            if (result is not { Accepted: true }) return Result(result!, nameof(c.Cell), c.Cell);
            return ManualOutcome.Ok($"已停用充电位 {charger.Code}" + (result.Message.Contains("没写进库") ? "（没写进库，后台接着重写，不要重复点）" : "") + (redirected.Count == 0 ? ""
                : $"；车 {string.Join("、", redirected)} 正在去该桩，已取消，停稳后重新选桩"));
        }

        /// <summary>停用 / 启用提升机。正在用它的车不取消：在提升机口、轿厢里的照常做完，还没开到口上的自己换一台</summary>
        private static async Task<ManualOutcome> SetLiftAsync(KernelSession s, KernelManualCommand c, string reason)
        {
            string id = c.Cell?.Trim() ?? "";
            if (s.Publication.Map.Facilities?.FirstOrDefault(f => f.Kind == ResourceKind.Lift && f.Code == $"LIFT-{id}") is not { } lift)
                return ManualOutcome.Ok($"提升机 {id} 不在内核的提升机清单里，内核本来就不派车去乘");
            var res = Resource.Lift(lift.Id);
            bool disable = c.Action == KernelManualAction.DisableLift;
            var ks = await s.Runtime.QueryAsync().ConfigureAwait(false);
            if (ks.Leases.Any(l => l.Status == LeaseStatus.Quarantined && l.Resource == res) == disable) return ManualOutcome.Ok($"提升机 {id} 已经是{(disable ? "停用" : "启用")}状态");
            var result = await s.Runtime.ManualAsync(disable ? new ManualCommand.QuarantineResource(res, reason) : new ManualCommand.ReleaseResourceQuarantine(res)).ConfigureAwait(false);
            if (!result.Accepted) return Result(result, nameof(c.Cell), c.Cell);
            var users = disable ? ks.Leases.Where(l => l.Status == LeaseStatus.Held && l.Resource == res).Select(l => l.OwnerRmsId).ToList() : [];
            return ManualOutcome.Ok($"已{(disable ? "停用" : "启用")}提升机 {id}" + (users.Count == 0 ? "" : $"；车 {string.Join("、", users)} 正在用它，已经在提升机口的照常做完，做不完的请在任务中心结束换层，会改走别的提升机"));
        }

        /// <summary>手动换层，只给目标层：系统选停车格</summary>
        private static async Task<ManualOutcome> MoveToLayerAsync(KernelSession s, KernelManualCommand c, VehicleView v)
        {
            // 手动换层开关关：人只给目标层，系统按层均衡同一规则（LayerParking）在目标层选停车格，再同 Move 提交
            var map = s.Publication.Map;
            if (c.Layer is not int layer || !map.HasLayer(layer))
                return ManualOutcome.Reject(nameof(c.Layer), ErrorEnum.参数不合法, c.Layer,
                    c.Layer is null ? "目标层不允许空" : $"第 {c.Layer} 层不在内核地图上");
            if (v.LastConfirmed.Layer == layer)
                return ManualOutcome.Reject(nameof(c.Layer), ErrorEnum.参数不合法, $"{v.RmsId}：第 {layer} 层",
                    $"车 {v.RmsId} 已在第 {layer} 层，不需要换层；要在本层移车请打开\"人工指定目标格\"填目标格");
            if (s.Coordinator == null)
                return NoCoordinator(c, "派车执行器未运行，系统无法选停车格");
            if (ClaimedReject(s, v.RmsId) is { } busy) return busy;
            if (!s.Coordinator.LayerParkingConfigured(layer))
                return ManualOutcome.Reject(nameof(c.Layer), ErrorEnum.内核拒绝, $"第 {layer} 层没有自由避让点",
                    $"第 {layer} 层没有配自由避让点（字典\"X层自由避让点\"没配或格码不在地图上），系统选不了停车格；请打开\"人工指定目标格\"填目标格");
            var goal = await s.Coordinator.LayerParkingGoalAsync(layer).ConfigureAwait(false);
            if (goal is null)
                return ManualOutcome.Reject(nameof(c.Layer), ErrorEnum.内核拒绝, $"第 {layer} 层暂无可用停车格",
                    $"第 {layer} 层的自由避让点都被占用、隔离或不可停车，暂时没有可用停车格；请稍后再试或打开\"人工指定目标格\"填目标格", nameof(ErrorCode.Conflict));
            string code = s.Publication.Codes.CodeOf(goal.CellIdx) ?? $"Cell{goal.CellIdx}";
            return await SubmitManualMoveAsync(s.Runtime, v.RmsId, goal.CellIdx, $"{code}（第 {layer} 层停车格，系统选）", nameof(c.Layer)).ConfigureAwait(false);
        }

        /// <summary>人工取货 / 放货：车空闲停稳、没有作业才做，做完同步货位有货状态</summary>
        private async Task<ManualOutcome> ServiceByHandAsync(KernelSession s, KernelManualCommand c, VehicleView v)
        {
            bool isPickUp = c.Action == KernelManualAction.PickUp;
            string label = isPickUp ? "取货（顶升）" : "放货（放下）";
            if (ClaimedReject(s, v.RmsId, "执行" + label) is { } busy) return busy;
            if (v.State != VehicleState.Idle || !v.IdleConfirmed)
            {
                var stateLabel = v.State switch
                {
                    VehicleState.Offline => "离线",
                    VehicleState.Locating => "定位中",
                    VehicleState.Working => "作业中",
                    VehicleState.Fault => "故障",
                    VehicleState.Maintenance => "维护",
                    VehicleState.Idle => "还没报空闲的",
                    _ => v.State.ToString(),
                };
                var msg = $"车 {v.RmsId} 当前处于{stateLabel}状态，需空闲且停稳后才能执行{label}";
                return ManualOutcome.Reject(nameof(c.Vehicle), ErrorEnum.内核拒绝, msg, msg, nameof(ErrorCode.Conflict));
            }
            int at = v.LastConfirmed.CellIdx;
            var cellType = s.Publication.Map.Cells[at].Type;
            bool wasCarrying = ManualCargo.IsCarrying(v);
            if (ManualCargo.RejectReason(isPickUp, wasCarrying) is { } bad)
                return ManualOutcome.Reject(nameof(c.Vehicle), ErrorEnum.内核拒绝, $"{v.RmsId}：{bad}", $"车 {v.RmsId} 不能{label}：{bad}", nameof(ErrorCode.Conflict));
            bool hadGoods = (await s.Runtime.QueryAsync().ConfigureAwait(false)).LoadedCells?.Contains(at) == true;
            var kind = isPickUp ? MoveKind.PickUp : MoveKind.DropOff;
            Task<VehicleServiceResult> Service() => s.Gateway.ServiceAsync(v.RmsId, kind, at);
            var res = await (s.Coordinator?.ServiceByHandAsync(v.RmsId, Service) ?? Service()).ConfigureAwait(false);
            if (!res.Ok)
                return ManualOutcome.Reject(nameof(c.Vehicle), ErrorEnum.内核拒绝, res.Reason, $"车 {v.RmsId} 原地{label}失败：{res.Reason}");
            string done = $"车 {v.RmsId} 原地{label}已完成";
            if (ManualCargo.CellLoadedAfter(isPickUp, wasCarrying, res.Empty) is not bool loaded)
                return ManualOutcome.Ok(done + (isPickUp ? "，但没有检测到货物，货位状态未改" : "，车上原本没有货，货位状态未改"));
            // 通道、输送口、提升机口等不是货位，内核不记有货状态：放货后要提醒人工处理
            if (cellType != CellType.Cell)
                return ManualOutcome.Ok(done + (loaded ? "，但此处不是货位，系统不会记录这里有货，请尽快人工处理" : ""));
            string note = await SyncCellLoadedAsync(s, at, loaded).ConfigureAwait(false);
            if (hadGoods == loaded) note += $"；操作前系统记的是{(hadGoods ? "有货" : "无货")}，和实际对不上，请核对这个货位的账";
            return ManualOutcome.Ok(done + note);
        }

        /// <summary>取消作业</summary>
        private static async Task<ManualOutcome> CancelJobAsync(KernelSession s, KernelManualCommand c, string op, string reason)
        {
            if (s.Coordinator == null)
                return NoCoordinator(c);
            if (string.IsNullOrWhiteSpace(c.JobId))
                return ManualOutcome.Reject(nameof(c.JobId), ErrorEnum.请求号不允许空, c.JobId, "作业号不允许空");
            var res = await s.Coordinator.CancelByHandAsync(c.JobId!, s.NowTick, reason, () => s.Bridge?.MarkCancelledAsync(c.JobId!, op) ?? Task.FromResult<string?>(null)).ConfigureAwait(false);
            return res.State != CancelJobState.Rejected
                ? ManualOutcome.Ok($"{res.State}：{res.Reason}")
                : ManualOutcome.Reject(nameof(c.JobId), ErrorEnum.内核拒绝, $"{c.JobId}：{res.Reason}", $"{res.State}：{res.Reason}");
        }

        /// <summary>人工取 / 放货后同步货位有货状态：先回写 WCS_CELL，再告诉内核（影响载货车通行）；写库失败照样告诉内核，但要提示人工核对</summary>
        private async Task<string> SyncCellLoadedAsync(KernelSession s, int cell, bool loaded)
        {
            string code = s.Publication.Codes.CodeOf(cell) ?? $"Cell{cell}";
            string state = loaded ? "有货" : "无货";
            try
            {
                await business.SetCellLoadedAsync(code, loaded).ConfigureAwait(false);
                return $"，货位 {code} 已改为{state}";
            }
            catch (Exception ex)
            {
                logger.LogError(DomainParameter.LogEventId, ex, "人工取放货后回写货位 {Cell} = {State} 失败，需人工核对。", code, state);
                return $"，但货位 {code} 的{state}状态写库失败，请人工核对并修改货位状态";
            }
            finally { await s.Runtime.SetGoodsStateAsync(cell, loaded).ConfigureAwait(false); }
        }

        private static ManualOutcome NoCoordinator(KernelManualCommand c, string message = "派车执行器未运行") =>
            ManualOutcome.Reject(nameof(c.Action), ErrorEnum.派车执行器未运行, c.Action, message, nameof(ErrorCode.Precondition));

        private static ManualOutcome BadCell(KernelManualCommand c, string why) => ManualOutcome.Reject(nameof(c.Cell), ErrorEnum.目标格不合法, c.Cell, why);

        /// <summary>在线的车正在原地取放货（作业的，或人工点的）：这时不能移车、取消路线、登记位置。断线的查不到做没做完，不拦</summary>
        private static bool Serving(KernelSession s, int rms) => s.Gateway.View(rms) is { Online: true } x && (x.InService || s.Coordinator?.ServingByHand(rms) == true);

        /// <summary>车有作业认领时不许人工移车、取放货（先取消作业），避免与派车执行器抢车</summary>
        private static ManualOutcome? ClaimedReject(KernelSession s, int rms, string what = "移车")
        {
            var claimed = s.Jobs?.All().FirstOrDefault(j => j.ClaimedBy == rms && JobRules.IsActive(j.Status));
            if (claimed == null) return null;
            var msg = $"车 {rms} 有作业 {claimed.JobId}（{claimed.Status}），请先取消作业再{what}";
            return ManualOutcome.Reject(nameof(KernelManualCommand.Vehicle), ErrorEnum.内核拒绝, $"{rms}：作业 {claimed.JobId}（{claimed.Status}）", msg, nameof(ErrorCode.Conflict));
        }

        /// <summary>人工移车提交（Move / MoveToLayer 共用）；label = 给操作员看的目标说明</summary>
        private static async Task<ManualOutcome> SubmitManualMoveAsync(ISiteRuntime rt, int rms, int cell, string label, string property)
        {
            // 人工移车同样经内核准入（来源 Manual：不要求认领、可去充电位、不校验依据）
            var m = await rt.SubmitMoveAsync(MoveAdmission.Manual, rms, cell, requestId: $"MAN-{rms}-{Guid.NewGuid():N}").ConfigureAwait(false);
            m = await rt.MoveSavedAsync(rms, m).ConfigureAwait(false);
            // 没写进库、或还没有结论：不是拒绝，内核已经接下
            if (m.Outcome == CommitOutcome.InProgress) return ManualOutcome.Ok($"还没写进库：车 {rms} 移到 {label}，后台接着写，写成后自动执行，不要重复点");
            // 排队时尚未下发（Accepted=false），内核会自动重试，不能提示操作员重复提交。
            if (m.Queued) return ManualOutcome.Ok(QueuedText(m, rms, label));
            if (m.Accepted) return ManualOutcome.Ok($"已下发移车到 {label}");
            // 前端按错误码显示标题，attemptedValue 只带具体原因。规划失败时 Message 已包含原因。
            return ManualOutcome.Reject(property, ErrorEnum.内核拒绝, m.Message, $"内核拒绝移车：{m.Message}");
        }

        /// <summary>移车请求排队时给操作员看的说明：车还没动、为什么、之后怎么办</summary>
        public static string QueuedText(MoveResult m, int rms, string label)
        {
            string why = m.FailReason switch
            {
                RouteFailReason.GoalOccupied => "目标格被占用",
                RouteFailReason.BlockedByParked => "路上停着别的车",
                RouteFailReason.BlockedByFrozen => "路被其他车占用或锁住",
                RouteFailReason.BlockedByQuarantine => "路上有隔离格",
                _ => m.Message,
            };
            return $"还没下发：车 {rms} 移到 {label} 的请求在排队（{why}），条件满足后自动执行；车长时间没动时，请查看报警记录后重新下发";
        }

        private static ManualOutcome Result(ManualResult r, string property, object? attempted)
        {
            string msg = string.IsNullOrWhiteSpace(r.Message) ? r.Outcome.ToString() : r.Message;
            return r.Accepted
                ? ManualOutcome.Ok(msg)
                : ManualOutcome.Reject(property, ErrorEnum.内核拒绝, $"{attempted}：{msg}", msg);
        }

        /// <summary>格码 → 全局格号（不在已发布地图上的格码拒绝）</summary>
        private static bool TryCell(KernelSession s, string? code, out int cell, out string why)
        {
            cell = -1;
            why = "";
            if (string.IsNullOrWhiteSpace(code)) { why = "格码不允许空"; return false; }
            if (!s.Publication.Codes.TryGetCell(code, out cell)) { why = $"格码 {code} 不存在（WCS_CELL 中没有该格，补齐后需重启内核）"; return false; }
            return true;
        }
    }
}
