using Kean.Domain.Device.CommandHandlers;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Vehicles.Galaxis;
using Kean.Infrastructure.Utilities;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// GALAXIS 穿梭板驱动（自定义 TCP）
    /// </summary>
    /// <remarks>
    /// 上行同时保留协议原值和监控页使用的四向车字段。调度内核独立接收原始帧，
    /// 这里的显示坐标不参与路径确认、停稳判断或下行任务编码。
    /// </remarks>
    public class FourWayVehicleGalaxisDriver : FourWayVehicleAbstractDriver
    {
        // 同一驱动实例服务多台车。只在同车、同任务临时漏读条码时沿用上次位置。
        private readonly ConcurrentDictionary<int, (int TaskNo, (int X, int Y, int Z) Cell)> _lastScan = new();

        /*
         * 初始化 Kean.Domain.Device.Drivers.FourWayVehicleGalaxisDriver 类的新实例
         */
        public FourWayVehicleGalaxisDriver(IServiceProvider serviceProvider, ILogger<AutoReceiveCommandHandler> logger)
            : base(serviceProvider, logger) { }

        /*
         * 实现 Kean.Domain.Device.Drivers.IDriver.DecodeInput 方法
         * 解析凯乐士协议驱动
         */
        public override Task<Data> DecodeInput(WCSDEVICE device, byte[] data)
        {
            var status = GalaxisCodec.DecodeStatus(data);
            if (status == null)
            {
                return Task.FromResult<Data>(null);
            }

            var errors = new List<int>();
            for (int byteIndex = 0; byteIndex < status.Warnings.Length; byteIndex++)
            {
                byte value = status.Warnings[byteIndex];
                for (int bitIndex = 0; bitIndex < 8; bitIndex++)
                {
                    if ((value & (1 << bitIndex)) != 0)
                    {
                        errors.Add(byteIndex * 8 + bitIndex + 1);
                    }
                }
            }
            string errorList = string.Join(';', errors);
            bool hasError = errors.Count > 0;
            int firstError = hasError ? errors[0] : 0;

            // 厂家表二：curX/Y/Z 在行驶中保持任务起点，完成后才更新到终点。
            // 原值随心跳推送，方便在监控报文中对照条码、行驶距离和任务回执。
            var raw = new JObject
            {
                ["seqNo"] = status.SeqNo,
                ["deviceType"] = status.DeviceType,
                ["deviceNo"] = status.DeviceNo,
                ["taskNo"] = status.TaskNo,
                ["taskResult"] = status.TaskResult,
                ["curX"] = status.CurX,
                ["curY"] = status.CurY,
                ["curZ"] = status.CurZ,
                ["distance"] = status.Distance,
                ["curBarcode"] = (long)status.Barcode,
                ["carStatus"] = status.CarStatus,
                ["palletStatus"] = status.PalletStatus,
                ["reserveStatus"] = status.ReserveStatus,
                ["driveDirection"] = status.DriveDirection,
                ["hasRack"] = status.HasRack,
                ["electric"] = status.Electric,
                ["ErrorList"] = errorList
            };
            FillMonitorFields(raw, status, device.Parameter?.Value<bool?>("swapXY") ?? false);

            // 现有状态比较逻辑按 HeartBeat 排除心跳序号，避免 500 ms 心跳被当成业务变化。
            raw["HeartBeat"] = status.SeqNo;

            DeviceState state = hasError || status.CarStatus == 5
                ? DeviceState.Error
                : status.CarStatus switch
                {
                    1 or 4 => DeviceState.Idle,
                    2 => DeviceState.Running,
                    3 => DeviceState.Charging,
                    6 => DeviceState.Hand,
                    _ => DeviceState.Error
                };

            var result = new Data
            {
                Raw = raw,
                Loaded = status.HasRack == 0 ? 1 : 0,
                State = state,
                Error = firstError,
                Instruction = status.TaskNo
            };

            if (status.SeqNo != 0)
            {
                // 沿用当前连接的心跳回复约定：原样回带序号、设备类型和车号，任务区留零。
                var ack = new byte[GalaxisCodec.CommandLength];
                ack[4] = (byte)status.SeqNo;
                ack[5] = (byte)status.DeviceType;
                ack[6] = (byte)status.DeviceNo;
                FrameFormat.Galaxis.Seal(ack);
                result["ack"] = ack;
            }

            return Task.FromResult(result);
        }

        /// <summary>
        /// 以下是 RCS 已有的兼容字段，不写进 Galaxis 的 TCP 报文。
        /// AutoConnectTcpCommandHandler.Refresh 和监控画布共用 Bay、Row、Tier。
        /// 监控详情栏读取小写 currentCell、realCell，保留旧字段 CurrentCell 兼容原调用方。
        /// 美光项目的地图货位码与 PLC 货位码相同，两处都随当前扫码格刷新。
        /// </summary>
        private void FillMonitorFields(JObject raw, GalaxisCodec.Status status, bool swapXY)
        {
            var (x, y, z) = MonitorPosition(status);
            // 先选实时位置，再按设备参数换轴一次。美光 swapXY=true，车 X=排、Y=列。
            // 例：条码 00 06 08 01 表示 X=6、Y=8、Z=1，地图货位为 01-08-06。
            int bay = swapXY ? y : x;
            int row = swapXY ? x : y;
            string cell = $"{z:D2}-{bay:D2}-{row:D2}";
            raw["Bay"] = bay;
            raw["Row"] = row;
            raw["Tier"] = z;
            raw["CurrentCell"] = cell;
            raw["currentCell"] = cell;
            raw["realCell"] = cell;

            // 表二第 53、54 行：换向看轮系到位信号，停车时 driveDirection=0 仍有朝向。
            // 0x24 主轨 X，0x13 子轨 Y。未知值不触发换向动画。
            if (status.ReserveStatus is 0x24 or 0x13)
            {
                raw["TowardX"] = status.ReserveStatus == 0x24 ? 1 : 0;
            }
            raw["MotionStatus"] = status.DriveDirection == 0 ? 0 : 1;

            // 表二第 52、55 行：托板和有货是独立信号，空顶时仍需显示顶升。
            // MonitorCanvas._applyRgvLift 沿用原四向车的高度编码，1=低位、3=顶升位。
            // Galaxis 托板 2 代表异常，不能当作监控的中位 2；未知高度保留上次显示。
            if (status.PalletStatus is 0 or 1)
            {
                raw["HighStatus"] = status.PalletStatus == 1 ? 3 : 1;
            }
            // 表二上报 hasRack=0 表示有货，和表一下发的带货标志取值相反。
            raw["PalletState"] = status.HasRack == 0 ? 1 : 0;
            raw["BatteryStatus"] = status.Electric;
            raw["ChargeStatus"] = status.CarStatus == 3 ? 1 : 0;
        }

        /// <summary>
        /// 协议表二第 50 行：curBarcode 按「属性、X、Y、Z」解码，整个值为 0 表示未扫码。
        /// 本地显示策略（非协议规定）：漏码或定位异常时沿用同一任务上次扫码格，避免画面跳回起点。
        /// 此时 raw.curBarcode 仍为 0，调度内核从原帧独立判断定位是否有效。
        /// 没有可用记录时回退到本帧逻辑坐标。正常到站后清记录，任务号循环时不会沿用旧位置。
        /// </summary>
        private (int X, int Y, int Z) MonitorPosition(GalaxisCodec.Status status)
        {
            var logical = (status.CurX, status.CurY, status.CurZ);
            var scanned = status.BarcodePosition;
            if (status.DriveDirection == 0 && status.CarStatus is 1 or 3)
            {
                _lastScan.TryRemove(status.DeviceNo, out _);
                return scanned ?? logical;
            }
            if (scanned is { } cell)
            {
                _lastScan[status.DeviceNo] = (status.TaskNo, cell);
                return cell;
            }
            if (_lastScan.TryGetValue(status.DeviceNo, out var last))
            {
                if (last.TaskNo == status.TaskNo)
                {
                    return last.Cell;
                }
                _lastScan.TryRemove(status.DeviceNo, out _);
            }
            return logical;
        }

        /*
         * 【TCP车辆链路补齐方案 §5】实现 Kean.Domain.Device.Drivers.IDriver.EncodeOutput(int, object) 方法
         * 驱动只组帧：data 必须是内核按地图换算好的 GalaxisCodec.Command，这里按 Galaxis 协议组成任务帧（不碰业务和地图）。
         * 其他类型显式拒绝，避免落到旧四向车协议的输出。
         */
        public override Task<byte[]> EncodeOutput(int device, object data) =>
            data is GalaxisCodec.Command cmd
                ? Task.FromResult(GalaxisCodec.EncodeCommand(cmd))
                : throw new NotSupportedException("Galaxis 驱动只接受内核换算好的 GalaxisCodec.Command。");

        /*
         * 【TCP车辆链路补齐方案 §5】实现 Kean.Domain.Device.Drivers.IDriver.EncodeOutput(Device, Instruction, InstructionHeader) 方法
         * Galaxis 车由内核下发，旧指令（Instruct/Reset/Clear/Acknowledge 等）一律拒绝，不再落到基类的 20 字节旧协议。
         */
        public override Task<byte[]> EncodeOutput(Models.Device device, Instruction instruction, InstructionHeader header) =>
            throw new NotSupportedException("Galaxis 车由内核下发，不支持旧指令（Instruct/Reset/Clear/Acknowledge 等）。");
    }
}
