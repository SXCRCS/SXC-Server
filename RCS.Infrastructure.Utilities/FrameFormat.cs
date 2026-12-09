using System;
using System.Buffers.Binary;

namespace Kean.Infrastructure.Utilities
{
    /// <summary>
    /// 自定义 TCP 报文的帧格式：帧头 + 长度字段 + 数据 + 校验 + 帧尾
    /// </summary>
    /// <remarks>
    /// 只描述“一帧长什么样”以及怎么补齐、怎么检查，不关心数据区每个字段的含义（那是业务层的事）。
    /// 校验范围：从帧头第 0 字节开始，到校验字段之前（不含校验和帧尾）。
    /// 长度字段：u16，值为整帧字节数（含帧头、长度、校验、帧尾）。
    /// 新协议只需要 new 一个 FrameFormat（或新增一个预设），收发流程不用改。
    /// </remarks>
    public sealed class FrameFormat
    {
        /// <summary>
        /// GALAXIS（华德）穿梭板：帧头 cd 20、帧尾 02 ba、长度大端、CRC16/MODBUS 低位在前  CRC 是小端
        /// 车做Client  RCS 做server  TCP 都是大端  高级名称网络字节序
        /// </summary>
        public static readonly FrameFormat Galaxis = new(
            head: [0xCD, 0x20],
            tail: [0x02, 0xBA],
            lengthAt: 2,
            lengthBigEndian: true,
            crc: Crc16.Modbus,
            crcLowFirst: true,
            maxLength: 1024,
            acceptUnfilledCrc: true);   // shk：真车上行帧 CRC 位为 00 00（厂家未填，两条真实报文均如此）；收帧时 00 00 视为"未填"照收，非 0 仍严格校验；下行帧 Seal 照常算 CRC【迁移方案§2.3.11 D-1 / F-1】

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.FrameFormat 类的新实例
        /// </summary>
        /// <param name="head">帧头字节</param>
        /// <param name="tail">帧尾字节，可为空数组</param>
        /// <param name="lengthAt">长度字段（u16）的偏移</param>
        /// <param name="lengthBigEndian">长度字段是否高位在前</param>
        /// <param name="crc">校验算法，null 表示没有校验</param>
        /// <param name="crcLowFirst">校验值是否低位在前</param>
        /// <param name="maxLength">一帧允许的最大字节数，超过的长度字段按错误处理 1024 单位是字节</param>
        /// <param name="acceptUnfilledCrc">shk：收帧时校验位全 0 是否视为"对方未填"而照收（默认 false = 严格校验）；作用逻辑：只放过 00 00，其它错值仍拒收【迁移方案§2.3.11 D-1】</param>
        public FrameFormat(byte[] head, byte[] tail, int lengthAt, bool lengthBigEndian, Crc16 crc, bool crcLowFirst, int maxLength, bool acceptUnfilledCrc = false)
        {
            AcceptUnfilledCrc = acceptUnfilledCrc;   // shk：见构造参数说明【迁移方案§2.3.11 D-1】
            ArgumentNullException.ThrowIfNull(head);
            ArgumentNullException.ThrowIfNull(tail);
            if (head.Length == 0)
            {
                throw new ArgumentException("帧头不能为空。", nameof(head));
            }
            if (lengthAt < head.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(lengthAt), "长度字段不能和帧头重叠。");
            }
            Head = head;
            Tail = tail;
            LengthAt = lengthAt;
            LengthBigEndian = lengthBigEndian;
            Crc = crc;
            CrcLowFirst = crcLowFirst;
            MaxLength = maxLength;
            if (maxLength < MinLength)
            {
                throw new ArgumentOutOfRangeException(nameof(maxLength), $"不能小于最小帧长 {MinLength}。");
            }
        }

        /// <summary>
        /// 获取帧头
        /// </summary>
        public byte[] Head { get; }

        /// <summary>
        /// 获取帧尾
        /// </summary>
        public byte[] Tail { get; }

        /// <summary>
        /// 获取长度字段的偏移
        /// </summary>
        public int LengthAt { get; }

        /// <summary>
        /// 获取长度字段是否高位在前
        /// </summary>
        public bool LengthBigEndian { get; }

        /// <summary>
        /// 获取校验算法，null 表示没有校验
        /// </summary>
        public Crc16 Crc { get; }

        /// <summary>
        /// 获取校验值是否低位在前
        /// </summary>
        public bool CrcLowFirst { get; }

        /// <summary>
        /// 获取一帧允许的最大字节数
        /// </summary>
        public int MaxLength { get; }

        /// <summary>
        /// shk：收帧时校验位全 0 是否视为"未填"照收；作用逻辑：Check(frame) 收帧口径用它，Check(frame, strictCrc: true) 发帧口径不用【迁移方案§2.3.11 D-1】
        /// </summary>
        public bool AcceptUnfilledCrc { get; }

        /// <summary>
        /// 获取读到长度字段所需的最少字节数（帧头和长度字段都已收到）
        /// </summary>
        public int HeaderLength => Math.Max(Head.Length, LengthAt + 2);

        /// <summary>
        /// 获取最小帧长（没有数据区的一帧）
        /// 头帧 + Crc16 + 尾帧
        /// </summary>
        public int MinLength => HeaderLength + CrcLength + Tail.Length;

        /// <summary>
        /// 获取校验字段的字节数
        /// </summary>
        public int CrcLength => Crc == null ? 0 : 2;

        /// <summary>
        /// 读取长度字段（缓冲区至少要有 HeaderLength 个字节）  
        /// Update KUn  根据配置完成大端模式  还是小端模式的转换 读取当前接收数据的长度
        /// </summary>
        /// <param name="buffer">以帧头开始的缓冲区</param>
        /// <returns>长度字段的值</returns>
        public int ReadLength(ReadOnlySpan<byte> buffer)
        {
            return LengthBigEndian ? BinaryPrimitives.ReadUInt16BigEndian(buffer[LengthAt..]) : BinaryPrimitives.ReadUInt16LittleEndian(buffer[LengthAt..]);
        }

        /// <summary>
        /// 补齐帧头、长度、校验、帧尾（数据区由调用方事先填好，帧长度就是 frame.Length）
        /// </summary>
        /// <param name="frame">整帧缓冲区</param>
        public void Seal(Span<byte> frame)
        {
            if (frame.Length < MinLength || frame.Length > MaxLength)
            {
                throw new ArgumentException($"帧长度 {frame.Length} 不在 {MinLength} 至 {MaxLength} 之间。", nameof(frame));
            }
            Head.CopyTo(frame);
            if (LengthBigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(frame[LengthAt..], (ushort)frame.Length);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(frame[LengthAt..], (ushort)frame.Length);
            }
            if (Crc != null)
            {
                int crcAt = frame.Length - Tail.Length - CrcLength;
                WriteCrc(frame[crcAt..], Crc.Compute(frame[..crcAt])); // 切片：只取校验字段之前的字节
            }
            Tail.CopyTo(frame[^Tail.Length..]);
        }

        /// <summary>
        /// 帧尾是否正确（长度字段说的帧长和帧尾位置对得上，说明帧的边界可信）
        /// </summary>
        /// <param name="frame">整帧</param>
        public bool TailMatches(ReadOnlySpan<byte> frame)
        {
            return Tail.Length == 0 || frame[^Tail.Length..].SequenceEqual(Tail);
        }

        /// <summary>
        /// 检查一整帧：帧头、长度字段、帧尾、校验
        /// Update for KUn 优化
        /// </summary>
        /// <param name="frame">整帧</param>
        /// <returns>通过返回 null，否则返回原因</returns>
        public string Check(ReadOnlySpan<byte> frame) => Check(frame, strictCrc: false);   // shk：收帧口径（FrameDecoder 调用），按 AcceptUnfilledCrc 放过未填的 CRC【迁移方案§2.3.11 D-1】

        /// <summary>
        /// shk：检查一整帧；strictCrc = true 为发帧口径（自己 Seal 的帧必须 CRC 正确），false 为收帧口径（按 AcceptUnfilledCrc 放过 00 00）【迁移方案§2.3.11 D-1】
        /// </summary>
        /// <param name="frame">整帧</param>
        /// <param name="strictCrc">是否严格校验 CRC（不放过全 0）</param>
        /// <returns>通过返回 null，否则返回原因</returns>
        public string Check(ReadOnlySpan<byte> frame, bool strictCrc)
        {
            // 头帧 + Crc16 + 尾帧   当前帧不能比最小帧长还小
            if (frame.Length < MinLength)
            {
                return $"帧太短（{frame.Length} 字节）";
            }
            //   当前帧不能比最大1024字节还大
            if (frame.Length > MaxLength)
            {
                return $"帧过长（{frame.Length} 字节）";
            }
            //检验整个报文的帧头对不对
            if (!frame[..Head.Length].SequenceEqual(Head))
            {
                return "帧头不对";
            }
            //校验当前报文长度和报文中上报的长度能否对应  对应不上 不接收
            int length = ReadLength(frame);
            if (length != frame.Length)
            {
                return $"长度字段 {length} 与实际 {frame.Length} 字节不符";
            }
            //校验尾帧对不对
            if (!TailMatches(frame))
            {
                return "帧尾不对";
            }

            if (Crc != null)
            {
                //校验范围：从头帧字段开始，到校验位字段结束（包含头帧，不包含校验位本身）CRC
                int crcAt = frame.Length - Tail.Length - CrcLength;
                //算出CRC 16 Modbus的结果
                ushort want = Crc.Compute(frame[..crcAt]);
                //取出客户端Client 上传的 CRC 16 Modbus 的校验结果
                ushort got = ReadCrc(frame[crcAt..]);
                //比对CRC16的校验值
                // shk：收帧口径下对方没填校验（00 00）照收；作用逻辑：Galaxis 真车上行不填 CRC，不放过会丢掉全部心跳【迁移方案§2.3.11 D-1 / F-1】
                if (want != got && !(got == 0 && AcceptUnfilledCrc && !strictCrc))
                {
                    return $"CRC 不对（收到 {got:X4}，应为 {want:X4}）";
                }
            }
            return null;
        }

        /*
         * 按配置的字节序写入校验值
         */
        private void WriteCrc(Span<byte> target, ushort crc)
        {
            if (CrcLowFirst)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(target, crc);
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(target, crc);
            }
        }

        /*
         * 按配置的字节序读取校验值
         */
        private ushort ReadCrc(ReadOnlySpan<byte> source)
        {
            return CrcLowFirst ? BinaryPrimitives.ReadUInt16LittleEndian(source) : BinaryPrimitives.ReadUInt16BigEndian(source);
        }
    }
}
