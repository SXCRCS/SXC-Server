using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Checks
{
    /// <summary>
    /// shk：一条指令发送前要查的检测表达式（交给 SendCheck 执行）。
    ///
    /// 指令所在路由边配了 ROUTE_CHECK → 用配的；没配 → 用下面的统一规则（S = 执行设备，F = 取货站台，T = 目标 / 放货站台）：
    ///   输送机 送出 / 正转 / 反转：自己有货、自己空闲、下一节没货（目标是输送机或穿梭车时）  → D{S};I{S};D-{T}
    ///   穿梭车 取货：起点有货、起点空闲；终点（同任务紧跟的送货目标）没货、空闲、没有逻辑有货
    ///                                                                                → D{F};I{F};D-{T};I{T};L-{T}
    ///   穿梭车 送货：终点空闲、终点没货                                                  → I{T};D-{T}
    ///   四向车：这里不查。发送时还没派车，查了也没用；由调度内核在派车去取货前、放货进站台口前查（规则 Kernel:Port，见 ForStation）
    ///   其它（穿梭车运动、提升机）：不查
    /// 穿梭车取货分两段：取货这条边配了 ROUTE_CHECK 就替换"起点"那段；紧跟的送货边配了就替换"终点"那段。
    /// "D 不写位"按设备类型默认：输送机 = 第 4 字节 .0。
    /// </summary>
    public static class SendCheckRules
    {
        /// <summary>
        /// 生成检测表达式（空串 = 不查）
        /// </summary>
        public static async Task<string> Build(Instruction instruction, IEnumerable<Instruction> group, Func<int, Task<Route>> getRoute, Func<string, Task<Models.Device>> getDevice)
        {
            async Task<string> Custom(int route)
            {
                var check = route > 0 ? (await getRoute(route))?.Check : null;
                return string.IsNullOrWhiteSpace(check) ? null : check.Trim();
            }
            var s = instruction.OriginalDevice;
            var t = instruction.DestinationDevice;
            switch (instruction.Type)
            {
                case InstructionType.ConveyorSend:
                case InstructionType.ConveyorForward:
                case InstructionType.ConveyorReverse:
                    {
                        var custom = await Custom(instruction.Route);
                        if (custom != null)
                        {
                            return custom;
                        }
                        var rule = $"D{s};I{s}";
                        if (!string.IsNullOrEmpty(t) && t != s && (await getDevice(t))?.Type is DeviceType.Conveyor or DeviceType.Rgv)
                        {
                            rule += $";D-{t}";
                        }
                        return rule;
                    }
                case InstructionType.RgvPickup:
                    {
                        var parts = new List<string> { await Custom(instruction.Route) ?? $"D{t};I{t}" };
                        var send = NextSend(instruction, group);
                        if (send?.Type == InstructionType.RgvSend)
                        {
                            var target = send.DestinationDevice;
                            parts.Add((send.Route != instruction.Route ? await Custom(send.Route) : null) ?? $"D-{target};I{target};L-{target}");
                        }
                        return string.Join(";", parts);
                    }
                case InstructionType.RgvSend:
                    return await Custom(instruction.Route) ?? $"I{t};D-{t}";
                case InstructionType.LanewayVirtual:
                    return string.Empty;
                default:
                    return await Custom(instruction.Route) ?? string.Empty;
            }
        }

        /// <summary>
        /// 不写设备号的规则补上站台号：D;I → D12033;I12033，L- → L-12034，D.4.3 → D12034.4.3
        /// </summary>
        public static string ForStation(string rule, string station) => Regex.Replace(rule ?? string.Empty, @"([DILTJ]-?)\s*(?=\.|;|；|$|\s)", $"${{1}}{station}", RegexOptions.IgnoreCase);

        /// <summary>
        /// 穿梭车取货后紧跟的送货（中间的"运动"跳过；遇到别的动作就算没有）
        /// </summary>
        public static Instruction NextSend(Instruction pickup, IEnumerable<Instruction> group)
        {
            var next = group?
                .Where(i => i.Index > pickup.Index && i.OriginalDevice == pickup.OriginalDevice && i.Type != InstructionType.RgvMove)
                .OrderBy(i => i.Index)
                .FirstOrDefault();
            return next?.Type == InstructionType.RgvSend ? next : null;
        }
    }
}
