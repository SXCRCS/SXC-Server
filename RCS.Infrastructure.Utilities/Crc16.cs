using System;

namespace Kean.Infrastructure.Utilities
{
    /// <summary>
    /// CRC16 校验（查表法）
    /// </summary>
    /// <remarks>
    /// 不同协议的 CRC16 只在五个参数上不同：多项式、初值、输入是否反转、输出是否反转、结果异或值。
    /// 换一个协议只需要 new 一个对应参数的实例（或新增一个预设），算法本身不用改。
    /// 这里的多项式统一按“正序”写法给出（MODBUS 的 0xA001 是 0x8005 的位镜像，是同一个多项式的反序写法）。
    /// 校验结果写入报文时的字节序（低位在前还是高位在前）不属于 CRC 算法，由使用方（FrameFormat）决定。
    /// 实例创建时生成 256 项查找表，之后只读，可多线程共用，建议作为静态实例复用。
    /// </remarks>
    public sealed class Crc16
    {
        /// <summary>
        /// CRC16/MODBUS，标准校验值（"123456789"）0x4B37   用的这个
        /// </summary>
        public static readonly Crc16 Modbus = new(0x8005, 0xFFFF, true, true, 0x0000);

        /// <summary>
        /// CRC16/ARC，标准校验值 0xBB3D
        /// </summary>
        public static readonly Crc16 Arc = new(0x8005, 0x0000, true, true, 0x0000);

        /// <summary>
        /// CRC16/CCITT-FALSE，标准校验值 0x29B1
        /// </summary>
        public static readonly Crc16 CcittFalse = new(0x1021, 0xFFFF, false, false, 0x0000);

        /// <summary>
        /// CRC16/XMODEM，标准校验值 0x31C3
        /// </summary>
        public static readonly Crc16 Xmodem = new(0x1021, 0x0000, false, false, 0x0000);

        /// <summary>
        /// CRC16/KERMIT，标准校验值 0x2189
        /// </summary>
        public static readonly Crc16 Kermit = new(0x1021, 0x0000, true, true, 0x0000);

        /// <summary>
        /// CRC16/X-25，标准校验值 0x906E
        /// </summary>
        public static readonly Crc16 X25 = new(0x1021, 0xFFFF, true, true, 0xFFFF);

        private readonly ushort _init; // 初值
        private readonly bool _reflectIn; // 输入是否反转（逐字节低位先算）
        private readonly bool _reflectOut; // 输出是否反转
        private readonly ushort _xorOut; // 结果异或值
        private readonly ushort[] _table = new ushort[256]; // 查找表

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.Crc16 类的新实例
        /// 这段代码是在"提前算出 256 种字节各自的 CRC 中间结果"，生成 _table；Modbus 走的是检查最低位、右移、异或 0xA001 的分支
        /// 后续就不用每次都算了  直接查找
        /// </summary>
        /// <param name="polynomial">多项式（正序写法，如 0x8005、0x1021）</param>
        /// <param name="init">初值</param>
        /// <param name="reflectIn">输入是否反转</param>
        /// <param name="reflectOut">输出是否反转</param>
        /// <param name="xorOut">结果异或值</param>
        public Crc16(ushort polynomial, ushort init, bool reflectIn, bool reflectOut, ushort xorOut)
        {
            //CRC16/MODBUS
            _init = init;
            //true
            _reflectIn = reflectIn;
            //true
            _reflectOut = reflectOut;
            //0x0000
            _xorOut = xorOut;
            //polynomial  = 》 0x8005
            ushort reversed = Reverse(polynomial); // 输入反转时查表按右移计算，用多项式的反序形式

            for (int i = 0; i < 256; i++)
            {
                ushort crc = (ushort)(reflectIn ? i : i << 8);
                for (int j = 0; j < 8; j++)
                {
                    if (reflectIn)
                    {
                        crc = (crc & 1) != 0 ? (ushort)((crc >> 1) ^ reversed) : (ushort)(crc >> 1);
                    }
                    else
                    {
                        crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ polynomial) : (ushort)(crc << 1);
                    }
                }
                _table[i] = crc;
            }
        }

        /// <summary>
        /// 计算校验值
        /// 校验范围：从头帧字段开始，到校验位字段结束（包含头帧，不包含校验位本身）
        /// </summary>
        /// <param name="data">参与校验的字节（用 Span 切片传入即可，不会拷贝）</param>
        /// <returns>CRC16 值</returns>
        public ushort Compute(ReadOnlySpan<byte> data)
        {
            //Crc16.Modbus  用的这个
            //提示下  就是 2个数的异或  就是 2个数相加或者相减对2取余数   对于二进制
            ushort crc = _init;
            foreach (byte b in data)
            {
                crc = _reflectIn ?
                    (ushort)((crc >> 8) ^ _table[(crc ^ b) & 0xFF]) :
                    (ushort)((crc << 8) ^ _table[((crc >> 8) ^ b) & 0xFF]);
            }
            if (_reflectIn != _reflectOut)
            {
                crc = Reverse(crc);
            }
            return (ushort)(crc ^ _xorOut);
        }

        /*
         * 16 位按位倒序0x8005=8×4096+0×256+0×16+5=32773
         * crc  x16+x15+x2+1  x 后面是次幂 crc modbus 固定除数
         * 转换成二进制逆序  
         */
        private static ushort Reverse(ushort value)
        {
            ushort result = 0;
            for (int i = 0; i < 16; i++, value >>= 1)
            {
                result = (ushort)((result << 1) | (value & 1));
            }
            return result;
        }
    }
}
