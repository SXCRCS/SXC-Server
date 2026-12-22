using Kean.Domain.Device.Connections;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Repositories;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Checks
{
    /// <summary>
    /// shk：发送检测表达式（配在 T_DEVICE_ROUTE.ROUTE_CHECK）。
    ///
    /// 每一项：字母 + 可选 "-"（取反）+ 设备号 + 可选 ".字节.位"；多项用 ";" 连接，全部满足才发。
    ///   D12001.4.0   第 4 字节 .0 = 1（有货）            D-12001.4.0   该位 = 0（没货）
    ///   T12001.4.1   第 4 字节 .1 = 1（顶升高位）        T-12001.4.1   该位 = 0（低位）
    ///   I12001       空闲（空闲或完成，即没在执行）     I-12001       不空闲
    ///   L12001       逻辑有货（WCS_CELL）               L-12001       没有逻辑有货
    ///   J12001       空闲且没货                         J-12001       不满足"空闲且没货"
    /// ".字节.位"：读标签里的第几个字节（从 0 数）、第几位（0~7）。
    ///
    /// 不写位时按设备类型的默认（程序里定义，见 DefaultBit）：
    ///   输送机：D = 4.0（载货检测），T = 4.1（顶升高低位）——按输送机协议第 4 字节
    ///   其它设备：D / J 用驱动解析出的载货（穿梭车 = 第 8 字节叉 1~3 载货任一）；T 必须写位
    ///
    /// 判断时对涉及的设备用它自己的连接现读一次原始字节（同一次检测里每台设备只读一次），
    /// 用它的驱动解出状态 / 载货；没有连接的设备用库里的状态。
    /// </summary>
    public sealed class SendCheck(IServiceProvider serviceProvider)
    {
        private static readonly Regex TermRegex = new(@"^([DILTJ])(-?)(\d+)(?:\.(\d+)\.(\d+))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// 检测项（Byte / Bit 为空 = 没写位）
        /// </summary>
        public sealed record Term(char Kind, bool Not, string Device, int? Byte, int? Bit, string Text);

        /// <summary>
        /// 设备类型的默认位（不写位时用）；没有默认位返回 null
        /// </summary>
        public static (int Byte, int Bit)? DefaultBit(DeviceType type, char kind) => (type, kind) switch
        {
            (DeviceType.Conveyor, 'D') or (DeviceType.Conveyor, 'J') => (4, 0),
            (DeviceType.Conveyor, 'T') => (4, 1),
            _ => null
        };

        /// <summary>
        /// 解析表达式，写错的项放进 errors
        /// </summary>
        public static List<Term> Parse(string expression, List<string> errors = null)
        {
            var terms = new List<Term>();
            if (string.IsNullOrWhiteSpace(expression))
            {
                return terms;
            }
            foreach (var raw in expression.Split([';', '；'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var text = raw.Replace(" ", "");
                var m = TermRegex.Match(text);
                if (!m.Success)
                {
                    errors?.Add(Regex.IsMatch(text, @"^[DILTJ]-?\d+\.\d+$", RegexOptions.IgnoreCase)
                        ? $"{raw} 位要写成 .字节.位，如 D12001.4.0"
                        : $"{raw} 写法不对");
                    continue;
                }
                int? b = m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : null;
                int? n = m.Groups[5].Success ? int.Parse(m.Groups[5].Value) : null;
                if (n > 7)
                {
                    errors?.Add($"{raw} 位只能 0~7");
                    continue;
                }
                terms.Add(new Term(char.ToUpperInvariant(m.Groups[1].Value[0]), m.Groups[2].Value == "-", m.Groups[3].Value, b, n, raw));
            }
            return terms;
        }

        /// <summary>
        /// 一项不满足（Term 为空 = 写法不对）；Unreadable = 设备读不到
        /// </summary>
        public sealed record Failure(Term Term, string Text, bool Unreadable = false);

        /// <summary>
        /// 检测；返回不满足的项（空 = 全部满足）
        /// </summary>
        public async Task<List<string>> Evaluate(string expression) => (await Check(expression)).ConvertAll(f => f.Text);

        /// <summary>
        /// 检测；返回不满足的项。strict：有连接的设备没读到字节，除逻辑有货外都算不满足（否则 "D-" 会把读不到当成没货）
        /// </summary>
        public async Task<List<Failure>> Check(string expression, bool strict = false)
        {
            var errors = new List<string>();
            var terms = Parse(expression, errors);
            var failed = errors.ConvertAll(e => new Failure(null, e));
            var snapshots = new Dictionary<string, Snapshot>();
            foreach (var term in terms)
            {
                if (!snapshots.TryGetValue(term.Device, out var snap))
                {
                    snapshots.Add(term.Device, snap = await Read(term.Device));
                }
                if (snap.Error != null)
                {
                    failed.Add(new Failure(term, $"{term.Text}：{snap.Error}", true));
                    continue;
                }
                if (strict && snap.Bytes == null && term.Kind != 'L')
                {
                    failed.Add(new Failure(term, $"{term.Text}：{term.Device} 读不到原始字节", true));
                    continue;
                }
                var (ok, actual) = await Judge(term, snap);
                if (ok == term.Not)
                {
                    failed.Add(new Failure(term, $"{term.Text}：{actual}"));
                }
            }
            return failed;
        }

        /// <summary>
        /// 判断一项（不含取反）；返回结果和实际情况说明
        /// </summary>
        private async Task<(bool, string)> Judge(Term term, Snapshot snap)
        {
            switch (term.Kind)
            {
                case 'D':
                    return Loaded(term, snap);
                case 'T':
                    var position = term.Bit.HasValue ? (term.Byte.Value, term.Bit.Value) : DefaultBit(snap.Device.Type, 'T');
                    return position.HasValue
                        ? BitOf(term.Device, snap, position.Value.Item1, position.Value.Item2)
                        : (false, $"{term.Device}（{snap.Device.Type}）没有默认顶升位，要写 .字节.位");
                case 'I':
                    return (IsFree(snap.State), $"{term.Device} 状态 {snap.State}");
                case 'L':
                    {
                        string cellCode;
                        try
                        {
                            cellCode = (await serviceProvider.GetRequiredService<ICellCommonRepository>().SelectCellByCellWMS(term.Device))?.cell_code;
                        }
                        catch (Exception ex)
                        {
                            // 查库失败按"不满足"处理（取反也不满足），不让异常打断发送流程
                            return (term.Not, $"{term.Device} 查逻辑有货失败：{ex.GetBaseException().Message}");
                        }
                        var logic = !string.IsNullOrEmpty(cellCode);
                        return (logic, logic ? $"{term.Device} 有逻辑有货" : $"{term.Device} 没有逻辑有货");
                    }
                case 'J':
                    var (loaded, loadedText) = Loaded(term, snap);
                    return (IsFree(snap.State) && !loaded, $"{term.Device} 状态 {snap.State}，{loadedText}");
                default:
                    return (false, "未知检测类型");
            }
        }

        /// <summary>
        /// 空闲：空闲或完成都算（完成 = 上一条做完等应答，设备没在动；以前驱动里的站台检查也是这么判的）
        /// </summary>
        private static bool IsFree(DeviceState state) => state is DeviceState.Idle or DeviceState.Finished;

        /// <summary>
        /// 有货：写了位按位；没写位按设备类型默认位；没有默认位用驱动解析出的载货
        /// </summary>
        private static (bool, string) Loaded(Term term, Snapshot snap)
        {
            var position = term.Bit.HasValue ? (term.Byte.Value, term.Bit.Value) : DefaultBit(snap.Device.Type, term.Kind);
            if (position.HasValue)
            {
                return BitOf(term.Device, snap, position.Value.Item1, position.Value.Item2);
            }
            return (snap.Loaded > 0, snap.Loaded > 0 ? $"{term.Device} 有货" : $"{term.Device} 没货");
        }

        /// <summary>
        /// 取位
        /// </summary>
        private static (bool, string) BitOf(string device, Snapshot snap, int index, int bit)
        {
            if (snap.Bytes == null)
            {
                return (false, $"{device} 读不到原始字节");
            }
            if (index >= snap.Bytes.Length)
            {
                return (false, $"{device} 只有 {snap.Bytes.Length} 字节，没有第 {index} 字节");
            }
            var value = (snap.Bytes[index] >> bit) & 1;
            return (value == 1, $"{device} 第{index}字节.{bit} = {value}");
        }

        /// <summary>
        /// 现读设备
        /// </summary>
        private async Task<Snapshot> Read(string id)
        {
            var repository = serviceProvider.GetRequiredService<IDeviceRepository>();
            var device = await repository.GetDevice(id);
            if (device == null)
            {
                return new Snapshot { Error = $"设备 {id} 不存在" };
            }
            var snap = new Snapshot { Device = device, State = device.State, Loaded = device.Loaded };
            if (device.Parameter?.TryGetValue("connection", out var c) == true)
            {
                try
                {
                    var connection = serviceProvider.GetService(Assembly.GetExecutingAssembly().GetType($"{typeof(IDeviceConnection).Namespace}.{c}")) as IDeviceConnection;
                    snap.Bytes = connection == null ? null : await connection.Read(id);
                    if (snap.Bytes != null && device.Driver != null)
                    {
                        var data = await Factory.CreateDriverInstance(device.Driver, serviceProvider).DecodeInput(device, snap.Bytes);
                        snap.State = data?.State ?? snap.State;
                        snap.Loaded = data?.Loaded ?? snap.Loaded;
                    }
                }
                catch (Exception ex)
                {
                    return new Snapshot { Error = $"读取 {id} 失败：{ex.GetBaseException().Message}" };
                }
            }
            return snap;
        }

        private sealed class Snapshot
        {
            public Models.Device Device;
            public byte[] Bytes;
            public DeviceState State;
            public int Loaded;
            public string Error;
        }
    }
}
