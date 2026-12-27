using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Domain.Device
{
    /// <summary>
    /// 一张控制单的设备指令怎么往下走，规则只在这里：做完一段、取消一段、整组结束。
    /// 自动上报、放货收尾、人工完成和取消都调这里；group = 改之前读到的整组指令
    /// </summary>
    public static class InstructionSteps
    {
        /// <summary>还没做完的状态</summary>
        public static readonly InstructionState[] Unfinished = [.. Enum.GetValues<InstructionState>().Where(s => s != InstructionState.Completed)];

        private static bool IsOpen(Instruction i) => i.State != InstructionState.Completed;

        /// <summary>是最后一段，但前面还有没做完的：这时做完或取消它都不等于整单结束，要拒绝</summary>
        public static bool EndsTooEarly(Instruction step, IEnumerable<Instruction> group) =>
            group.All(i => i.Index <= step.Index) && group.Any(i => i.Index < step.Index && IsOpen(i));

        /// <summary>做完一段：减路径负载、放行下一段。只有第一次做完才算，返回是不是；重复上报的什么都不改</summary>
        public static async Task<bool> CompleteAsync(IInstructionRepository instructions, IDeviceRepository devices, Instruction step, IEnumerable<Instruction> group)
        {
            if (!await instructions.UpdateState(step.Id, InstructionState.Completed, Unfinished).ConfigureAwait(false)) return false;
            await PassAsync(instructions, devices, step, group).ConfigureAwait(false);
            return true;
        }

        /// <summary>取消一段：删掉，后面的接着做</summary>
        public static async Task RemoveAsync(IInstructionRepository instructions, IDeviceRepository devices, Instruction step, IEnumerable<Instruction> group)
        {
            await instructions.DeleteInstruction(step.Id).ConfigureAwait(false);
            if (IsOpen(step)) await PassAsync(instructions, devices, step, group).ConfigureAwait(false);   // 已做完的，做完时放行过了
        }

        /// <summary>整组结束：删指令、解锁设备，还没做完的路径减负载（做完的，做完时减过了）</summary>
        public static async Task EndGroupAsync(IInstructionRepository instructions, IDeviceRepository devices, IReadOnlyCollection<Instruction> group)
        {
            await instructions.DeleteInstruction([.. group.Select(i => i.Id)]).ConfigureAwait(false);
            foreach (var items in group.GroupBy(i => i.OriginalDevice))
            {
                await devices.UnlockDevice(items.Key, [.. items.Select(i => i.Id)]).ConfigureAwait(false);
            }
            foreach (var route in group.Where(i => i.Task > 0 && i.Route > 0 && IsOpen(i)).Select(i => i.Route).Distinct())
            {
                await devices.LoadRoute(route, -1).ConfigureAwait(false);
            }
        }

        /// <summary>这一段过去了：它的路径上没有别的没做完的段就减负载；放行剩下的第一条没做完的段，它是“未开始”才放行（中间的段可能已取消，序号不一定连续）</summary>
        private static async Task PassAsync(IInstructionRepository instructions, IDeviceRepository devices, Instruction step, IEnumerable<Instruction> group)
        {
            var left = group.Where(i => i.Id != step.Id && IsOpen(i)).ToList();
            if (step.Task > 0 && step.Route > 0 && left.All(i => i.Route != step.Route))
            {
                await devices.LoadRoute(step.Route, -1).ConfigureAwait(false);
            }
            if (left.MinBy(i => i.Index) is { } next)
            {
                await instructions.UpdateState(next.Id, InstructionState.Ready, [InstructionState.Created]).ConfigureAwait(false);
            }
        }
    }
}
