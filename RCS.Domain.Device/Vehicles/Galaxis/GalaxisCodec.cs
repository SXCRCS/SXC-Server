#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
using System.Buffers.Binary;
using Kean.Infrastructure.Utilities;

namespace Kean.Domain.Device.Vehicles.Galaxis;

/// <summary>
/// shk：GALAXIS 穿梭板协议的字节级编解码（纯函数，不碰连接、数据库、内核状态，便于按真实报文逐字节单测）。
/// shk：帧格式复用主程序 FrameFormat.Galaxis（帧头 CD 20、长度 u16 大端 = 整帧字节数、CRC16/MODBUS 低位在前、帧尾 02 BA）；数据区多字节整数一律大端。
/// shk：字段偏移来自协议表与真实报文核对（迁移方案 §2.3.11 第一节第 9 条），参考工程《四向车RCS服务》GalaxisProtocol.cs 的填法【迁移方案§2.3.11 / §3.3.1】
/// </summary>
public static class GalaxisCodec {
    /// <summary>shk：心跳 / 状态帧（车 → RCS）长度</summary>
    public const int StatusLength = 51;
    /// <summary>shk：任务帧 / 心跳应答帧（RCS → 车）长度</summary>
    public const int CommandLength = 25;
    /// <summary>shk：设备类型：穿梭板（任务帧填 1）</summary>
    public const byte DeviceTypeShuttle = 1;
    /// <summary>shk：任务号上限（单字节 1～255 循环，0 表示没有任务）</summary>
    public const int MaxTaskNo = 255;

    /// <summary>shk：任务类型（协议 taskType）</summary>
    public static class TaskTypes {
        public const byte XMinus = 1, XPlus = 2, YMinus = 3, YPlus = 4;
        public const byte Lift = 5;          // 顶升（取货）
        public const byte Lower = 6;         // 放下（放货）
        public const byte SetPosition = 7;   // 设置坐标（换层到位后告诉车新坐标）
        public const byte EmergencyStop = 9; // 急停（协议没有"取消"，只有急停）
        public const byte SelfRecover = 20;  // 定位异常自恢复（distance = 回退距离）
    }

    /// <summary>shk：任务终点站点类型（协议 taskEndNodeType）</summary>
    public static class NodeTypes {
        public const byte Normal = 0, Turning = 1, LiftWait = 2, Lift = 3, Charger = 5, StorageBoard = 6;
    }

    /// <summary>shk：解析后的心跳 / 状态帧（字段名与协议表一致）</summary>
    public sealed record Status(
        int SeqNo, int DeviceType, int DeviceNo, int TaskNo, int TaskResult,
        int CurX, int CurY, int CurZ, long Distance, uint Barcode,
        int CarStatus, int PalletStatus, int ReserveStatus, int DriveDirection, int HasRack, int Electric,
        byte[] Warnings, int ComponentType, long Usage) {
        /// <summary>shk：条码属性字节（curBarcode 第 1 字节）；0 = 没扫到码</summary>
        public int BarcodeAttr => (int)(Barcode >> 24);
        /// <summary>shk：条码里的实时坐标（curBarcode = 属性、X、Y、Z 四字节；厂家日志的 1282801 只是十进制拼接，不是数值）；没扫到码为 null【§2.3.11 F-3】</summary>
        public (int X, int Y, int Z)? BarcodePosition => Barcode == 0 ? null : ((int)((Barcode >> 16) & 0xFF), (int)((Barcode >> 8) & 0xFF), (int)(Barcode & 0xFF));
    }

    /// <summary>shk：一条下行任务帧的字段（坐标都是车坐标）</summary>
    public sealed record Command(
        int DeviceNo, int TaskNo, byte TaskType, uint DistanceMm,
        int Sx, int Sy, int Sz, int Ex, int Ey, int Ez, byte HasRack, byte EndNodeType);

    /// <summary>shk：解析状态帧；长度不符返回 null（帧头 / 长度 / 帧尾 / CRC 已由连接层 FrameDecoder 校验，上行 CRC 00 00 视为未填照收）</summary>
    public static Status? DecodeStatus(byte[]? f) {
        if (f == null || f.Length != StatusLength) return null;
        return new Status(
            f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11],
            BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(12, 4)), BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(16, 4)),
            f[20], f[21], f[22], f[23], f[24], f[25],
            f.AsSpan(26, 15).ToArray(), BinaryPrimitives.ReadUInt16BigEndian(f.AsSpan(41, 2)), BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(43, 4)));
    }

    /// <summary>
    /// shk：心跳应答帧：报文号原样回带、设备号回带，deviceType 填 0、其余为 0（与厂家样例逐字节一致，用户确认 D-5）；
    /// shk：作用逻辑：seqNo = 0 的帧是"收到任务后的状态回复"，不应答，返回 null【迁移方案§2.3.11 D-5】
    /// </summary>
    public static byte[]? EncodeHeartbeatAck(int seqNo, int deviceNo) {
        if (seqNo == 0) return null;
        var frame = new byte[CommandLength];
        frame[4] = (byte)seqNo;
        frame[5] = 0;
        frame[6] = (byte)deviceNo;
        FrameFormat.Galaxis.Seal(frame);
        return frame;
    }

    /// <summary>shk：对一帧状态帧直接生成应答（链路桥接在连接层快路调用，不等内核、不等数据库）</summary>
    public static byte[]? AckFor(byte[]? statusFrame) =>
        statusFrame is { Length: StatusLength } f ? EncodeHeartbeatAck(f[4], f[6]) : null;

    /// <summary>shk：编码任务帧；字段越界抛 InvalidOperationException（不截断、不猜）。任务帧报文号写 0（只有心跳应答回带报文号）</summary>
    public static byte[] EncodeCommand(Command c) {
        Check(c.DeviceNo, 1, 255, "车载设备号");
        Check(c.TaskNo, 1, MaxTaskNo, "任务号");
        Check(c.Sx, 0, 255, "起点 x"); Check(c.Sy, 0, 255, "起点 y"); Check(c.Sz, 0, 255, "起点 z");
        Check(c.Ex, 0, 255, "终点 x"); Check(c.Ey, 0, 255, "终点 y"); Check(c.Ez, 0, 255, "终点 z");
        var frame = new byte[CommandLength];
        frame[4] = 0;
        frame[5] = DeviceTypeShuttle;
        frame[6] = (byte)c.DeviceNo;
        frame[7] = (byte)c.TaskNo;
        frame[8] = c.TaskType;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(9, 4), c.DistanceMm);
        frame[13] = (byte)c.Sx; frame[14] = (byte)c.Sy; frame[15] = (byte)c.Sz;
        frame[16] = (byte)c.Ex; frame[17] = (byte)c.Ey; frame[18] = (byte)c.Ez;
        frame[19] = c.HasRack;
        frame[20] = c.EndNodeType;
        FrameFormat.Galaxis.Seal(frame);
        return frame;
    }

    /// <summary>shk：解析任务帧（TCP 模拟车与单测用）；长度不符返回 null</summary>
    public static Command? DecodeCommand(byte[]? f) {
        if (f == null || f.Length != CommandLength) return null;
        return new Command(f[6], f[7], f[8], BinaryPrimitives.ReadUInt32BigEndian(f.AsSpan(9, 4)),
                           f[13], f[14], f[15], f[16], f[17], f[18], f[19], f[20]);
    }

    /// <summary>shk：编码状态帧（TCP 模拟车与单测用）；crcFilled = false 时 CRC 位留 00 00（模拟真车上行不填 CRC，§2.3.11 F-1）</summary>
    public static byte[] EncodeStatus(Status s, bool crcFilled = false) {
        var f = new byte[StatusLength];
        f[4] = (byte)s.SeqNo; f[5] = (byte)s.DeviceType; f[6] = (byte)s.DeviceNo; f[7] = (byte)s.TaskNo; f[8] = (byte)s.TaskResult;
        f[9] = (byte)s.CurX; f[10] = (byte)s.CurY; f[11] = (byte)s.CurZ;
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(12, 4), (uint)s.Distance);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(16, 4), s.Barcode);
        f[20] = (byte)s.CarStatus; f[21] = (byte)s.PalletStatus; f[22] = (byte)s.ReserveStatus; f[23] = (byte)s.DriveDirection;
        f[24] = (byte)s.HasRack; f[25] = (byte)s.Electric;
        s.Warnings.AsSpan(0, Math.Min(15, s.Warnings.Length)).CopyTo(f.AsSpan(26, 15));
        BinaryPrimitives.WriteUInt16BigEndian(f.AsSpan(41, 2), (ushort)s.ComponentType);
        BinaryPrimitives.WriteUInt32BigEndian(f.AsSpan(43, 4), (uint)s.Usage);
        FrameFormat.Galaxis.Seal(f);
        if (!crcFilled) { f[47] = 0; f[48] = 0; }
        return f;
    }

    /// <summary>shk：条码 4 字节拼装（属性、X、Y、Z）</summary>
    public static uint Barcode(int attr, int x, int y, int z) => (uint)((attr & 0xFF) << 24 | (x & 0xFF) << 16 | (y & 0xFF) << 8 | (z & 0xFF));

    /// <summary>
    /// shk：故障位编号 = 字节序号 × 8 + 位序号 + 1（与错误编码表"//40、急停被激活" = 第 4 字节第 7 位一致）。
    /// shk：作用逻辑：协议表说前 7 字节是异常、后 8 字节是监测数据，错误编码表又在第 8～10 字节定义了故障位；两份都照顾：前 7 字节每位都算，第 8～14 字节只认 faultMasks 列出的位（可配，默认同参考工程）【迁移方案§2.3.11 D-10】
    /// </summary>
    public static List<int> FaultBits(byte[] warnings, IReadOnlyDictionary<int, byte>? faultMasks = null) {
        faultMasks ??= DefaultFaultMasks;
        var bits = new List<int>();
        for (int i = 0; i < warnings.Length; i++) {
            int mask = i < 7 ? 0xFF : faultMasks.GetValueOrDefault(i);
            int v = warnings[i] & mask;
            for (int b = 0; b < 8; b++) if ((v & (1 << b)) != 0) bits.Add(i * 8 + b + 1);
        }
        return bits;
    }

    /// <summary>shk：第 8～14 字节中算故障的位（错误编码表：8 = 定位 / 扫码 / 顶升到位 / 障碍物，9 = 伺服报警与通信，10 = 托盘倾斜掉落等）</summary>
    public static readonly IReadOnlyDictionary<int, byte> DefaultFaultMasks = new Dictionary<int, byte> { [8] = 0xFF, [9] = 0xFF, [10] = 0x17 };

    /// <summary>shk：下一任务号：1～255 循环且与上一次不同（0 / 越界视为从 1 起）【迁移方案§2.3.11 第四节】</summary>
    public static int NextTaskNo(int previous) => previous is >= 1 and < MaxTaskNo ? previous + 1 : 1;

    private static void Check(int v, int min, int max, string name) {
        if (v < min || v > max) throw new InvalidOperationException($"Galaxis {name} {v} 超出协议范围 {min}～{max}");
    }
}
