#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Vehicles.Galaxis;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
namespace Kean.Infrastructure.Connection.Kernel.Galaxis;

/// <summary>
/// shk：Galaxis 车型编解码：状态帧 → 规范化状态、规范化命令 → 任务帧（字段填法见迁移方案 §2.3.11 第四节字段表）。
/// shk：位置：curBarcode 非 0 时用条码坐标（实时）；逻辑坐标 curX / Y / Z 是"任务起点，完成后为终点"，只作停稳兜底【迁移方案§2.3.11 第三节 / F-3】
/// 【TCP车辆链路补齐方案 §5】driverOf：车号 → 该车的原程序驱动（来源与上行一致：T_DEVICE_MAIN.DEVICE_DRIVER），下行组帧交给驱动，本类只做地图换算。
/// </summary>
public sealed class GalaxisVehicleCodec(GalaxisWireMap wire, GalaxisOptions options, Func<int, IDriver?> driverOf) : IVehicleCodec {
    public string Protocol => "Galaxis";
    public GalaxisWireMap Wire => wire;
    public GalaxisOptions Options => options;

    public VehicleStatus? Decode(byte[] frame) {
        var s = GalaxisCodec.DecodeStatus(frame);
        return s == null ? null : Normalize(s);
    }

    /// <summary>
    /// shk：协议字段 → 规范化状态（纯函数，可在任意线程调用）。作用逻辑：上行改由原程序驱动（FourWayVehicleGalaxisDriver.DecodeInput）解码，
    /// shk：AutoReceiveTcpCommandHandler 把原驱动的字段组装成 Status 后调这里规范化（车坐标 → 全局格、故障码表、运行态），内核不再解析上行字节；
    /// shk：Decode(byte[]) 保留给验收 / 模拟链路用，两条路径共用这一份规范化逻辑
    /// </summary>
    public VehicleStatus Normalize(GalaxisCodec.Status s) {
        int? cell = s.BarcodePosition is { } p ? wire.ToCell(p.X, p.Y, p.Z) : null;
        int? logical = s.CurX == 0 && s.CurY == 0 && s.CurZ == 0 ? null : wire.ToCell(s.CurX, s.CurY, s.CurZ);
        var result = s.TaskResult switch {
            0 => VehicleTaskResult.Success,
            1 => VehicleTaskResult.Received,
            2 => VehicleTaskResult.Duplicate,
            4 => VehicleTaskResult.Relocate,
            _ => VehicleTaskResult.Error,
        };
        // shk：carStatus 4（管制 / 手动静止）不当空闲——现主程序旧驱动把它当 Idle（FourWayVehicleGalaxisDriver.cs:97-106）与协议不符，这里不照搬（§2.3.11 F-5）
        var run = s.CarStatus switch {
            1 => VehicleRunState.Ready,
            2 => VehicleRunState.Busy,
            3 => VehicleRunState.Charging,
            4 => VehicleRunState.Manual,
            5 => VehicleRunState.Fault,
            6 => VehicleRunState.ManualMoving,
            _ => VehicleRunState.Unknown,
        };
        // shk：告警位按码表分成"停车故障"与"只提示"（D-10）
        var bits = GalaxisCodec.FaultBits(s.Warnings, options.FaultMasks);
        return new VehicleStatus(
            s.SeqNo, s.TaskNo, result, cell, logical, run, s.DriveDirection != 0,
            // hasRack 是"车上方有没有货"，不是车上载货：空车停在货位下方也报有货。托板在下位一定是空车；在上位且有货才算载货；
            // 在上位却报无货（开关可能误报）、托板异常时都说不清，沿用上一次，不当成空车
            s.PalletStatus switch { 0 => LoadState.Empty, 1 when s.HasRack == options.HasRackLoadedValue => LoadState.Loaded, _ => null },
            s.PalletStatus switch { 0 => false, 1 => true, _ => null }, s.PalletStatus == 2,
            s.Electric == 0 ? null : s.Electric,   // shk：电量 0 = 读取失败，不更新（§2.3.11 第三节）
            bits.Where(b => !options.IsWarningOnly(b)).ToList(), s.TaskResult, s.CarStatus,
            bits.Where(options.IsWarningOnly).ToList(), s.HasRack == options.HasRackLoadedValue);
    }

    public string Describe(int code) => $"{code}:{options.FaultText(code)}";

    /// <summary>
    /// 【TCP车辆链路补齐方案 §5】两步：① 地图换算成 GalaxisCodec.Command（BuildCommand）；② 用该车的驱动组帧（driver.EncodeOutput）。
    /// </summary>
    public async Task<EncodedCommand> EncodeAsync(int rmsId, VehicleCommand c) {
        var warnings = new List<string>();
        var cmd = BuildCommand(rmsId, c, warnings);
        var driver = driverOf(rmsId) ?? throw new InvalidOperationException($"车 {rmsId} 没有配置驱动，无法组帧");
        var frame = await driver.EncodeOutput(rmsId, cmd).ConfigureAwait(false);
        return new EncodedCommand(frame, warnings);
    }

    // 【TCP车辆链路补齐方案 §5】原 Encode 的地图换算部分原样搬出：VehicleCommand → GalaxisCodec.Command（越界 / 不合协议抛 InvalidOperationException，警告收集到 warnings）
    private GalaxisCodec.Command BuildCommand(int rmsId, VehicleCommand c, List<string> warnings) {
        int dev = options.DeviceNoOf(rmsId);
        var (sx, sy, sz) = wire.ToCar(c.FromCell);
        var (ex, ey, ez) = wire.ToCar(c.ToCell);
        byte rack = (byte)(c.Loaded ? 1 : 0);   // shk：行驶帧 hasRack 按步骤填（协议第 29 行）：取货发 0、载货去终点发 1，和车上的有货开关无关
        GalaxisCodec.Command cmd = c.Kind switch {
            VehicleCommandKind.Move => new(dev, c.TaskNo, Direction(sx, sy, sz, ex, ey, ez),
                (uint)wire.DistanceMm(c.FromCell, c.ToCell, c.Axis, warnings), sx, sy, sz, ex, ey, ez, rack, wire.EndNodeType(c.ToCell)),
            // shk：取货发 hasRack 0、放货发 1（协议表）；原地动作起终点同为当前格、距离 0
            VehicleCommandKind.PickUp => new(dev, c.TaskNo, GalaxisCodec.TaskTypes.Lift, 0, sx, sy, sz, sx, sy, sz, 0, 0),
            VehicleCommandKind.DropOff => new(dev, c.TaskNo, GalaxisCodec.TaskTypes.Lower, 0, sx, sy, sz, sx, sy, sz, 1, 0),
            // shk：换层到位后告诉车新坐标：起终点都填目标层坐标，终点类型按提升机（D-8）
            VehicleCommandKind.SetPosition => new(dev, c.TaskNo, GalaxisCodec.TaskTypes.SetPosition, 0, ex, ey, ez, ex, ey, ez, rack, options.LiftNodeType),
            VehicleCommandKind.EmergencyStop => new(dev, c.TaskNo, GalaxisCodec.TaskTypes.EmergencyStop, 0, sx, sy, sz, sx, sy, sz, rack, 0),
            VehicleCommandKind.SelfRecover => new(dev, c.TaskNo, GalaxisCodec.TaskTypes.SelfRecover, (uint)Math.Max(0, c.BackMm), sx, sy, sz, sx, sy, sz, rack, 0),
            _ => throw new InvalidOperationException($"Galaxis 不支持命令 {c.Kind}"),
        };
        return cmd;
    }

    public int NextTaskNo(int previous) => GalaxisCodec.NextTaskNo(previous);

    // shk：方向由车坐标差决定：只能一个轴变化、不能换层（四向车一条任务一条同层直线）
    private static byte Direction(int sx, int sy, int sz, int ex, int ey, int ez) {
        if (sz != ez) throw new InvalidOperationException($"行驶段起终点不在同一层（{sz} → {ez}）");
        int dx = ex - sx, dy = ey - sy;
        if (dx != 0 && dy == 0) return dx > 0 ? GalaxisCodec.TaskTypes.XPlus : GalaxisCodec.TaskTypes.XMinus;
        if (dy != 0 && dx == 0) return dy > 0 ? GalaxisCodec.TaskTypes.YPlus : GalaxisCodec.TaskTypes.YMinus;
        throw new InvalidOperationException($"行驶段起终点不在同一直线上（({sx},{sy}) → ({ex},{ey})）");
    }
}
