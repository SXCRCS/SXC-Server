using Kean.Domain;
using Kean.Domain.Device;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Lifts;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection.Kernel
{
    /// <summary>
    /// shk：提升机换层提供者（实现内核的 ILiftServiceProvider，2026-12-18 换层重构，替换原 ElevatorLiftPortProvider）：
    /// shk：按内核提升机清单（编号 → 设备号）把内核的换层单步转给提升机服务 LiftService，换层指令组写 T_DEVICE_TASK。
    /// shk：没有一台配了设备号的提升机返回 null（内核不允许换层）。提升机通道在服务里第一次用到时才建（OPC 连接归原程序）。
    /// </summary>
    public sealed class LiftServiceProvider(ILiftOperator lifts, IBackgroundWorkUnit<IInstructionRepository> instructions, ILoggerFactory loggers) : ILiftServiceProvider
    {
        public Task<LiftBinding> CreateAsync(IReadOnlyList<LiftOptions> options, CancellationToken ct = default)
        {
            var logger = loggers.CreateLogger<LiftServiceProvider>();
            var devices = new Dictionary<int, string>();
            foreach (var l in options ?? [])
            {
                if (l.DeviceId <= 0 || !devices.TryAdd(l.Id, l.DeviceId.ToString()))
                {
                    logger.LogWarning(DomainParameter.LogEventId, "内核提升机 {LiftId}（{Code}）没配设备号或编号重复，不能换层。", l.Id, l.Code);
                }
            }
            if (devices.Count == 0)
            {
                return Task.FromResult<LiftBinding>(null);
            }
            logger.LogInformation(DomainParameter.LogEventId, "提升机换层服务已接入：{Lifts}。", string.Join(", ", devices.Select(d => $"{d.Key}→{d.Value}")));
            return Task.FromResult(new LiftBinding(
                new KernelLiftService(lifts, devices),
                new LiftTaskLog(lifts, devices, instructions, loggers.CreateLogger<LiftTaskLog>())));
        }
    }

    /// <summary>shk：内核换层单步 → 提升机服务（内核提升机编号换成设备号）</summary>
    internal sealed class KernelLiftService(ILiftOperator lifts, IReadOnlyDictionary<int, string> devices) : ILiftService
    {
        public Task<LiftStepResult> SendPickupAsync(int liftId, int layer, int taskNo, CancellationToken ct = default) =>
            Run(liftId, d => lifts.SendPickupAsync(d, layer, taskNo, ct));

        public Task<LiftStepResult> WaitEntryReadyAsync(int liftId, int layer, int taskNo, CancellationToken ct = default) =>
            Run(liftId, d => lifts.WaitEntryReadyAsync(d, layer, taskNo, ct));

        public Task<LiftStepResult> EntryDoneAndSendAsync(int liftId, int toLayer, int taskNo, CancellationToken ct = default) =>
            Run(liftId, d => lifts.EntryDoneAndSendAsync(d, toLayer, taskNo, ct));

        public Task<LiftStepResult> WaitExitReadyAsync(int liftId, int toLayer, int taskNo, CancellationToken ct = default) =>
            Run(liftId, d => lifts.WaitExitReadyAsync(d, toLayer, taskNo, ct));

        public Task<LiftStepResult> ExitDoneAsync(int liftId, CancellationToken ct = default) =>
            Run(liftId, d => lifts.ExitDoneAsync(d, ct));

        public async Task<LiftTaskNoResult> ReadTaskNoAsync(int liftId, CancellationToken ct = default)
        {
            if (!devices.TryGetValue(liftId, out var device))
            {
                return new LiftTaskNoResult(false, 0, $"内核提升机 {liftId} 没配设备号");
            }
            var (r, status) = await lifts.ReadStatusAsync(device, ct).ConfigureAwait(false);
            return new LiftTaskNoResult(r.Ok, status?.TaskNo ?? 0, r.Reason);
        }

        private async Task<LiftStepResult> Run(int liftId, Func<string, Task<LiftResult>> step)
        {
            if (!devices.TryGetValue(liftId, out var device))
            {
                return new LiftStepResult(false, $"内核提升机 {liftId} 没配设备号");
            }
            var r = await step(device).ConfigureAwait(false);
            return new LiftStepResult(r.Ok, r.Reason, r.Fault, r.MaybeSent);
        }
    }

    /// <summary>
    /// shk：换层设备指令组台账：写旧设备指令表 T_DEVICE_TASK（约定见 Domain.Device.Lifts.LiftChangeRows）。
    /// 读写都经后台工作单元：只开作用域不会提交，写入会被回滚。
    /// shk：取车、送车任务号在 1~1000 里循环取，避开表里在用的换层任务号；建组串行，防两台提升机同时取到同一个号。
    /// 也避开这台提升机现在报的任务号：重启后从 1 重新取，撞上就会把上一单的"完成"当成这一单的。
    /// </summary>
    internal sealed class LiftTaskLog(ILiftOperator lifts, IReadOnlyDictionary<int, string> devices, IBackgroundWorkUnit<IInstructionRepository> instructions, ILogger logger) : ILiftTaskLog
    {
        private static readonly SemaphoreSlim CreateGate = new(1, 1);
        private static int _lastNo = LiftChangeRows.TaskNoMin - 1;

        public async Task<(LiftTaskGroup Group, string Busy)> CreateAsync(int rmsId, int liftId, int fromLayer, int toLayer, CancellationToken ct = default)
        {
            if (!devices.TryGetValue(liftId, out var device))
            {
                throw new InvalidOperationException($"内核提升机 {liftId} 没配设备号");
            }
            var from = await lifts.GetTargetAsync(device, fromLayer, ct).ConfigureAwait(false);
            var to = await lifts.GetTargetAsync(device, toLayer, ct).ConfigureAwait(false);
            var (_, now0) = await lifts.ReadStatusAsync(device, ct).ConfigureAwait(false);
            LiftTaskGroup made = null;
            await CreateGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var (group, busy) = await instructions.Execute(async repo =>
                {
                    var rows = (await repo.GetInstructions().ConfigureAwait(false)).Where(LiftChangeRows.Is).ToList();
                    // shk：一台提升机一次只做一个换层：它的换层行只要还在（残留的、行不全的也算）就不建新组
                    if (rows.FirstOrDefault(i => i.OriginalDevice == device) is { } open)
                    {
                        return ((LiftTaskGroup)null, $"组 {open.Task}，{(LiftChangeRows.TryParse(open, out var rms, out _) ? $"车 {rms}" : "车号读不出")}");
                    }
                    var used = rows.Select(i => i.Number).ToHashSet();
                    if (now0 != null) used.Add(now0.TaskNo);
                    int pickupNo = NextNo(used);
                    used.Add(pickupNo);
                    int sendNo = NextNo(used);
                    var created = new LiftTaskGroup(LiftChangeRows.GroupBase + pickupNo, pickupNo, sendNo);
                    var parameters = new JObject { ["rms"] = rmsId, ["lift"] = liftId, ["from"] = fromLayer, ["to"] = toLayer }.ToString(Newtonsoft.Json.Formatting.None);
                    var now = DateTime.Now;
                    for (int index = 0; index < 4; index++)
                    {
                        var type = LiftChangeRows.StepTypes[index];
                        await repo.CreateInstruction(new Instruction
                        {
                            Task = created.Group,
                            Barcode = $"车{rmsId}",
                            Index = index,
                            Type = type,
                            Original = $"{fromLayer}层",
                            OriginalDevice = device,
                            OriginalCoordinate = "",
                            Destination = $"{toLayer}层",
                            DestinationDevice = type switch
                            {
                                InstructionType.ElevatorPickup => from.Found ? from.Target.ToString() : "",
                                InstructionType.ElevatorSend => to.Found ? to.Target.ToString() : "",
                                _ => "",
                            },
                            DestinationCoordinate = "",
                            Parameters = parameters,
                            Number = type switch { InstructionType.ElevatorPickup => pickupNo, InstructionType.ElevatorSend => sendNo, _ => 0 },
                            State = InstructionState.Created,
                            Timestamp = now,
                            remark = $"车{rmsId} 换层 {fromLayer}层→{toLayer}层",
                        }).ConfigureAwait(false);
                    }
                    made = created;
                    return (created, (string)null);
                }, cancellationToken: ct).ConfigureAwait(false);
                if (group == null)
                {
                    return (null, busy);
                }
                logger.LogInformation(DomainParameter.LogEventId, "换层指令组 {Group}：车 {Rms}，提升机 {Device}，{From} 层 → {To} 层，取车任务号 {Pickup}，送车任务号 {Send}。",
                    group.Group, rmsId, device, fromLayer, toLayer, group.PickupTaskNo, group.SendTaskNo);
                return (group, null);
            }
            catch when (made != null)
            {
                // 提交时连接断了，可能其实写进去了：留着会一直占住这台提升机，别的车都换不了层
                await FinishAsync(made, false, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            finally
            {
                CreateGate.Release();
            }
        }

        public async Task MarkAsync(LiftTaskGroup group, LiftStep step, LiftStepState state, string note = null, CancellationToken ct = default)
        {
            var s = state switch
            {
                LiftStepState.Running => InstructionState.Running,
                LiftStepState.Done => InstructionState.Completed,
                LiftStepState.Fault => InstructionState.Error,
                _ => InstructionState.Created,
            };
            await instructions.Execute(async repo =>
            {
                var row = (await repo.GetInstructions((nameof(Instruction.Task), group.Group)).ConfigureAwait(false))
                    .FirstOrDefault(i => i.Index == (int)step);
                if (row != null)   // shk：行已被人工删除 / 完成时不处理
                {
                    await repo.UpdateState(row.Id, s, [row.State], note).ConfigureAwait(false);
                }
            }, cancellationToken: ct).ConfigureAwait(false);
        }

        public async Task FinishAsync(LiftTaskGroup group, bool exited, CancellationToken ct = default)
        {
            await instructions.Execute(async repo =>
            {
                var rows = (await repo.GetInstructions((nameof(Instruction.Task), group.Group)).ConfigureAwait(false)).ToList();
                if (exited && rows.FirstOrDefault(i => i.Index == (int)LiftStep.Exit) is { } exit)   // 删的时候留痕按现在的状态记
                {
                    await repo.UpdateState(exit.Id, InstructionState.Completed, [exit.State]).ConfigureAwait(false);
                }
                await repo.DeleteInstruction([.. rows.Select(i => i.Id)]).ConfigureAwait(false);
            }, cancellationToken: ct).ConfigureAwait(false);
            logger.LogInformation(DomainParameter.LogEventId, "换层指令组 {Group} 完成，已删除。", group.Group);
        }

        public async Task<IReadOnlyList<LiftOpenGroup>> LoadOpenAsync(CancellationToken ct = default)
        {
            var rows = await instructions.Execute(async repo => (await repo.GetInstructions().ConfigureAwait(false)).Where(LiftChangeRows.Is).ToList(),
                cancellationToken: ct).ConfigureAwait(false);
            var open = new List<LiftOpenGroup>();
            foreach (var g in rows.GroupBy(i => i.Task))
            {
                var steps = g.OrderBy(i => i.Index).ToList();
                if (steps.Count != 4 || steps.Where((i, n) => i.Index != n || i.Type != LiftChangeRows.StepTypes[n]).Any()
                    || !LiftChangeRows.TryParse(steps[0], out var rms, out var lift, out var from, out var to) || from <= 0 || to <= 0 || from == to)
                {
                    logger.LogWarning(DomainParameter.LogEventId, "换层指令组 {Group} 的行不全或参数读不出，不能接着做，请在任务中心处理。", g.Key);
                    continue;
                }
                open.Add(new LiftOpenGroup(rms, lift, from, to, new LiftTaskGroup(g.Key, steps[0].Number, steps[2].Number),
                    steps.Select(i => i.State switch
                    {
                        InstructionState.Running => LiftStepState.Running,
                        InstructionState.Completed => LiftStepState.Done,
                        InstructionState.Error => LiftStepState.Fault,
                        _ => LiftStepState.Waiting,
                    }).ToArray(), steps.Max(i => (long)i.Id)));
            }
            return open.OrderByDescending(o => o.Order).ToList();
        }

        private static int NextNo(HashSet<int> used)
        {
            for (int n = 0; n < LiftChangeRows.TaskNoMax; n++)
            {
                _lastNo = _lastNo >= LiftChangeRows.TaskNoMax ? LiftChangeRows.TaskNoMin : _lastNo + 1;
                if (!used.Contains(_lastNo))
                {
                    return _lastNo;
                }
            }
            throw new InvalidOperationException("换层任务号 1~1000 全部在用");
        }
    }
}
