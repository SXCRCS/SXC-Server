using System;

namespace Kean.Domain.Device.Protocols
{
    /// <summary>
    /// shk：托盘库提升机车换层协议（纯编解码，不做任何 I/O）。设计见 docs/提升机换层重构设计.md 第三节。
    ///
    /// 下行 DB1（WCS → PLC），16 字节，按字段写（只改本次要改的字段）：
    ///   00 头字节：1 下发新命令 / 2 收到完成后应答 / 4 手动复位（先写 0 再写 4）；PLC 收到后清 0
    ///   01 指令：2 取车（到起始层）/ 3 送车（到目标层）
    ///   02~03 任务号 1~30000（大端 Int16）
    ///   04~07 目标输送机号（层间线设备号，大端 DInt）
    ///   08 入车完成：5（车在轿厢停稳后写，送车要靠它）
    ///   09 出车完成：6（车离开层间线后写，提升机解锁；PLC 收到 6 后自清 5、6）
    ///   10~15 备用
    /// 上行 DB2（PLC → WCS），16 字节：
    ///   00 固定 1；01 状态 0 空闲 / 1 执行 / 2 完成 / 其它 故障码（30 手动，150 起报警）
    ///   02~03 当前任务号（大端 Int16）；04~07 层号（大端 DInt）
    ///   08 开关：.0 轿厢内有物 / .1 楼层到位 / .2 允许四向车进入 / .3 允许四向车离开
    /// </summary>
    public static class ElevatorProtocol
    {
        /// <summary>DB1 / DB2 长度（字节）</summary>
        public const int Length = 16;

        // ===== DB1 字段偏移 =====
        /// <summary>DB1 头字节偏移</summary>
        public const int HeadOffset = 0;
        /// <summary>DB1 命令体（指令、任务号、目标设备）起始偏移，共 <see cref="CommandBodyLength"/> 字节</summary>
        public const int CommandBodyOffset = 1;
        /// <summary>DB1 命令体长度：字节 1~7</summary>
        public const int CommandBodyLength = 7;
        /// <summary>DB1 入车完成偏移（写 5）</summary>
        public const int EntryDoneOffset = 8;
        /// <summary>DB1 出车完成偏移（写 6）</summary>
        public const int ExitDoneOffset = 9;

        // ===== DB1 取值 =====
        /// <summary>头字节：清 0（复位第一步）</summary>
        public const byte HeadClear = 0;
        /// <summary>头字节：下发新命令</summary>
        public const byte HeadCommand = 1;
        /// <summary>头字节：收到完成后应答</summary>
        public const byte HeadAck = 2;
        /// <summary>头字节：手动复位（先写 0 再写 4）</summary>
        public const byte HeadReset = 4;
        /// <summary>入车完成取值</summary>
        public const byte EntryDoneValue = 5;
        /// <summary>出车完成取值</summary>
        public const byte ExitDoneValue = 6;

        /// <summary>任务号范围（协议 Int16，1~30000）</summary>
        public const int TaskNoMin = 1;
        /// <summary>任务号范围（协议 Int16，1~30000）</summary>
        public const int TaskNoMax = 30000;

        /// <summary>
        /// 编码命令体（DB1 字节 1~7）：指令、任务号（大端 Int16）、目标层间线设备号（大端 DInt）。
        /// 头字节不在里面：通道先写命令体，再单独把头写成 1。
        /// </summary>
        public static byte[] EncodeCommandBody(ElevatorCommand command, int taskNo, uint target)
        {
            if (command != ElevatorCommand.Pickup && command != ElevatorCommand.Send)
            {
                throw new ArgumentOutOfRangeException(nameof(command), command, "提升机命令只有取车 2、送车 3");
            }
            if (taskNo < TaskNoMin || taskNo > TaskNoMax)
            {
                throw new ArgumentOutOfRangeException(nameof(taskNo), taskNo, $"提升机任务号须在 {TaskNoMin}~{TaskNoMax}");
            }
            return
            [
                /* 01 指令     */ (byte)command,
                /* 02 任务号   */ (byte)(taskNo >> 8),
                /* 03 任务号   */ (byte)taskNo,
                /* 04 目标设备 */ (byte)(target >> 24),
                /* 05 目标设备 */ (byte)(target >> 16),
                /* 06 目标设备 */ (byte)(target >> 8),
                /* 07 目标设备 */ (byte)target,
            ];
        }

        /// <summary>解码 DB2（至少 9 字节）；数据不够返回 null</summary>
        public static ElevatorStatus Decode(byte[] data)
        {
            if (data == null || data.Length < 9)
            {
                return null;
            }
            return new ElevatorStatus(
                State: data[1],
                TaskNo: (short)((data[2] << 8) | data[3]),
                Layer: (data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7],
                Sensor: data[8]);
        }
    }

    /// <summary>提升机命令（DB1 字节 1）</summary>
    public enum ElevatorCommand : byte
    {
        /// <summary>取车：到起始层层间线接车</summary>
        Pickup = 2,
        /// <summary>送车：载车到目标层层间线</summary>
        Send = 3,
    }

    /// <summary>提升机 DB2 解码结果</summary>
    /// <param name="State">字节 1：0 空闲 / 1 执行 / 2 完成 / 其它 故障码</param>
    /// <param name="TaskNo">字节 2~3：当前任务号</param>
    /// <param name="Layer">字节 4~7：当前层号</param>
    /// <param name="Sensor">字节 8：开关位</param>
    public sealed record ElevatorStatus(byte State, int TaskNo, int Layer, byte Sensor)
    {
        /// <summary>状态 0：空闲</summary>
        public bool Idle => State == 0;
        /// <summary>状态 1：执行中</summary>
        public bool Running => State == 1;
        /// <summary>状态 2：完成（等应答）</summary>
        public bool Completed => State == 2;
        /// <summary>状态 &gt; 2：故障（故障码 = State）</summary>
        public bool Faulted => State > 2;
        /// <summary>.0 轿厢内有物</summary>
        public bool CabinOccupied => (Sensor & 0x01) != 0;
        /// <summary>.1 楼层到位</summary>
        public bool AtFloor => (Sensor & 0x02) != 0;
        /// <summary>.2 允许四向车进入</summary>
        public bool AllowEnter => (Sensor & 0x04) != 0;
        /// <summary>.3 允许四向车离开</summary>
        public bool AllowExit => (Sensor & 0x08) != 0;

        /// <summary>这条命令（任务号）已完成、等应答</summary>
        public bool IsCompleted(int taskNo) => Completed && TaskNo == taskNo;

        /// <summary>提升机已经收下这条命令：在执行，或已完成等应答</summary>
        public bool HasTaken(int taskNo) => (Running || Completed) && TaskNo == taskNo;

        /// <summary>进车门控：空闲 + 停在这一层 + .0 无物 + .1 到位 + .2 允许进车。.1 只说明停在某一层，不说明是哪层，所以要核对层号</summary>
        public bool EntryReady(int layer) => Idle && Layer == layer && !CabinOccupied && AtFloor && AllowEnter;

        /// <summary>出车门控：停在这一层 + .1 到位 + .3 允许出车</summary>
        public bool ExitReady(int layer) => Layer == layer && AtFloor && AllowExit;
    }
}
