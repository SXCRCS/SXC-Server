using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;

namespace Kean.Domain.Device.Lifts
{
    /// <summary>
    /// shk：换层设备指令组在旧设备指令表 T_DEVICE_TASK 里的约定（2026-12-18 换层重构，用户确认 4 步放 T_DEVICE_TASK）：
    /// shk：  一组 4 行，TASK_GROUP = GroupBase + 取车任务号；TASK_ORDER 0 取车 / 1 车进提升机 / 2 送车 / 3 车出提升机；
    /// shk：  TASK_START_DEVICE = 提升机设备号，TASK_END_DEVICE = 层间线设备号（conveyor{层}）；TASK_NUMBER = 取车 / 送车的提升机任务号（1~1000），进 / 出车行为 0；
    /// shk：  TASK_PARAMS = {"rms":车号,"lift":内核提升机编号,"from":起始层,"to":目标层}；状态只用 Created / Running / Completed / Error，从不 Ready。
    /// shk：这些行只归提升机服务 / 内核管：AutoSend（只发 Ready）不发；旧接收事件处理（按任务号查行）、AutoComplete 跳过；
    /// shk：人工"重发"转提升机服务，"完成指令组 / 删除指令组"转内核结束换层（不写 6）。
    /// </summary>
    public static class LiftChangeRows
    {
        /// <summary>shk：组号基数：组号 = 基数 + 取车任务号，避开 WMS 任务号</summary>
        public const int GroupBase = 2_000_000_000;
        /// <summary>shk：换层任务号范围 1~1000（避开旧指令号 1001~30000）</summary>
        public const int TaskNoMin = 1;
        public const int TaskNoMax = 1000;

        /// <summary>shk：4 步的指令类型（按 TASK_ORDER 0~3）</summary>
        public static readonly IReadOnlyList<InstructionType> StepTypes =
            [InstructionType.ElevatorPickup, InstructionType.ElevatorCarEnter, InstructionType.ElevatorSend, InstructionType.ElevatorCarExit];

        /// <summary>shk：是不是换层指令组的行</summary>
        public static bool Is(Instruction i) =>
            i != null && i.Task > GroupBase && i.Task <= GroupBase + TaskNoMax
            && i.Type is InstructionType.ElevatorPickup or InstructionType.ElevatorCarEnter or InstructionType.ElevatorSend or InstructionType.ElevatorCarExit;

        /// <summary>shk：从行的 TASK_PARAMS 取车号、内核提升机编号；取不到返回 false</summary>
        public static bool TryParse(Instruction i, out int rmsId, out int liftId) => TryParse(i, out rmsId, out liftId, out _, out _);

        /// <summary>shk：同上，另取起始层、目标层（没有为 0）</summary>
        public static bool TryParse(Instruction i, out int rmsId, out int liftId, out int fromLayer, out int toLayer)
        {
            rmsId = liftId = fromLayer = toLayer = 0;
            try
            {
                var p = string.IsNullOrWhiteSpace(i?.Parameters) ? null : JObject.Parse(i.Parameters);
                rmsId = p?.Value<int?>("rms") ?? 0;
                liftId = p?.Value<int?>("lift") ?? 0;
                fromLayer = p?.Value<int?>("from") ?? 0;
                toLayer = p?.Value<int?>("to") ?? 0;
            }
            catch (Exception)
            {
                return false;
            }
            return rmsId > 0 && liftId > 0;
        }
    }
}
