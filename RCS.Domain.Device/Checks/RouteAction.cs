using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Kean.Domain.Device.Checks
{
    /// <summary>
    /// shk：路由边动作配方（T_DEVICE_ROUTE.ROUTE_ACTION）。
    ///
    /// 写这条边要生成的动作，";" 分隔，按顺序生成 T_DEVICE_TASK；动作码 = 协议命令字：
    ///   输送机：1 正转（自己到自己）、2 反转、6 送出
    ///   穿梭车：2 取货、3 送货、7 运动
    ///   提升机：2 取货、3 送货（提升机课题再细化）
    ///   0      这条边不生成指令
    /// 谁执行：
    ///   不写前缀 → 边两端谁是关键设备（穿梭车、提升机）谁执行；两端都不是 → 起点执行；两端都是 → 必须写前缀
    ///   S 前缀 → 起点设备执行；E 前缀 → 终点设备执行
    /// 命令目标：执行的是起点 → 目标是终点；执行的是终点 → 目标是起点；起终点是同一台（自己到自己）→ 目标是自己。
    /// 例：12020→11001 配 "2" 或 "7;2"（车先运动再取货 @12020）；11001→12004 配 "3" 或 "7;3"；12015→12020 配 "6"；两端都动 "S6;E2"。
    /// 为空 = 按设备驱动默认拆分（原来的做法）。
    /// </summary>
    public static class RouteAction
    {
        private static readonly Regex StepRegex = new(@"^([SE])?(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// 动作码 → 指令类型
        /// </summary>
        public static InstructionType? TypeOf(DeviceType type, int code) => (type, code) switch
        {
            (DeviceType.Conveyor, 1) => InstructionType.ConveyorForward,
            (DeviceType.Conveyor, 2) => InstructionType.ConveyorReverse,
            (DeviceType.Conveyor, 6) => InstructionType.ConveyorSend,
            (DeviceType.Rgv, 2) => InstructionType.RgvPickup,
            (DeviceType.Rgv, 3) => InstructionType.RgvSend,
            (DeviceType.Rgv, 7) => InstructionType.RgvMove,
            (DeviceType.Elevator, 2) => InstructionType.ElevatorPickup,
            (DeviceType.Elevator, 3) => InstructionType.ElevatorSend,
            _ => null
        };

        /// <summary>
        /// 关键设备（不写前缀时由它执行）
        /// </summary>
        public static bool IsKey(Models.Device device) => device.Type is DeviceType.Rgv or DeviceType.Elevator;

        /// <summary>
        /// 按配方生成这条边的指令；配方写错返回 null 并给出 error
        /// </summary>
        public static List<Instruction> Build(Route edge, Models.Device start, Models.Device end, string action, out string error)
        {
            error = null;
            var result = new List<Instruction>();
            foreach (var raw in (action ?? string.Empty).Split([';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var m = StepRegex.Match(raw.Replace(" ", ""));
                if (!m.Success)
                {
                    error = $"{raw} 写法不对（应为 动作码 或 S/E+动作码）";
                    return null;
                }
                var code = int.Parse(m.Groups[2].Value);
                if (code == 0)
                {
                    continue;
                }
                Models.Device executor;
                if (m.Groups[1].Success)
                {
                    executor = char.ToUpperInvariant(m.Groups[1].Value[0]) == 'S' ? start : end;
                }
                else if (IsKey(start) && IsKey(end) && start.Id != end.Id)
                {
                    error = $"{raw}：{start.Id}、{end.Id} 两端都是关键设备，要写 S 或 E 指定谁执行";
                    return null;
                }
                else
                {
                    executor = IsKey(end) && !IsKey(start) ? end : start;
                }
                var target = start.Id == end.Id ? start : (executor.Id == start.Id ? end : start);
                var type = TypeOf(executor.Type, code);
                if (type == null)
                {
                    error = $"{raw}：{executor.Id}（{executor.Type}）没有动作码 {code}";
                    return null;
                }
                result.Add(new Instruction
                {
                    Type = type.Value,
                    OriginalDevice = executor.Id,
                    OriginalCoordinate = string.Empty,
                    DestinationDevice = target.Id,
                    DestinationCoordinate = string.Empty,
                    Route = edge.Id
                });
            }
            return result;
        }
    }
}
