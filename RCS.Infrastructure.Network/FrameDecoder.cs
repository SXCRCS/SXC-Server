using Kean.Infrastructure.Utilities;
using System;
using System.Collections.Generic;

namespace Kean.Infrastructure.Network
{
    /// <summary>
    /// 帧解码器：把 TCP 字节流切成一帧一帧的完整报文
    /// </summary>
    /// <remarks>
    /// TCP 是字节流，TcpServer.DataReceived 给出的数据可能是半帧，也可能一次带好几帧（粘包），
    /// 所以不能收到什么就当一帧去校验，必须先按帧头和长度字段凑齐一整帧，再校验 CRC。
    /// 每个连接（每个 Socket）要有自己的实例，实例内部保存还没凑齐的半帧；同一个连接的数据按到达顺序依次交给 Feed，
    /// 不同连接的实例互不影响。Feed 不是线程安全的，同一实例不要并发调用。
    /// 解码规则：
    /// 1. 找帧头，帧头之前的杂乱字节丢弃；
    /// 2. 读长度字段，长度不合理（小于最小帧长或大于上限）说明这个“帧头”是误判，向后挪一个字节重新找；
    /// 3. 字节不够就等下一次数据；够了就整帧校验；
    /// 4. 校验失败时，若帧尾位置正确则认为帧边界可信，整帧丢弃；否则只挪一个字节重新找，避免长度字段损坏时吞掉后面的好帧。
    /// 丢弃的内容通过 Rejected 事件通知（用于记日志），业务层只会拿到校验通过的完整帧。
    /// sealed 不允许被继承
    /// </remarks>
    public sealed class FrameDecoder
    {
        private readonly FrameFormat _format; // 帧格式
        private readonly byte[] _buffer; // 缓冲区，保存还没凑齐的数据
        private int _count; // 缓冲区里有效字节数

        /// <summary>
        /// 初始化 Kean.Infrastructure.Network.FrameDecoder 类的新实例
        /// </summary>
        /// <param name="format">帧格式</param>
        public FrameDecoder(FrameFormat format)
        {
            ArgumentNullException.ThrowIfNull(format);
            _format = format;
            _buffer = new byte[format.MaxLength * 2]; // 剩余半帧不超过一帧上限，留够一帧的空间继续接收
        }

        /// <summary>
        /// 丢弃数据时发生（杂乱数据、长度异常、校验失败等）
        /// </summary>
        public event EventHandler<FrameEventArgs> Rejected;

        /// <summary>
        /// 清空缓冲区（连接断开重连后调用，避免上一次连接遗留的半帧干扰新连接）
        /// </summary>
        public void Reset()
        {
            _count = 0;
        }

        /// <summary>
        /// 送入收到的数据，取出其中所有校验通过的完整帧
        /// </summary>
        /// <param name="data">本次收到的数据（长度不限）</param>
        /// <returns>完整帧列表，没有凑齐时为空</returns>
        public IReadOnlyList<byte[]> Feed(ReadOnlySpan<byte> data)
        {
            //Feed(data):
            //frames = []                     ← 结果筐（本轮空的）
            //while 还有数据:
            //    data → 追加进 _buffer       ← 原料入池
            //    Decode(frames)              ← 加工：完整帧进筐，半帧留池，垃圾丢掉
            //return frames                   ← 交筐（0 / 1 / N 条完整帧）

            //ReadOnlySpan<byte> data  只读 只看不能更改
            var frames = new List<byte[]>();
            while (data.Length > 0) // 还有没倒完的数据？
            {
                // 缓冲区装不下时分批处理：每批处理完，剩余半帧一定小于一帧上限，所以一定能腾出空间
                // _buffer = new byte[format.MaxLength * 2]; 初始化的大小是固定的  
                int size = Math.Min(data.Length, _buffer.Length - _count); //size = min(剩余数据, 抽屉空位)  // 这批倒多少（装得下全倒，装不下倒满）
                data[..size].CopyTo(_buffer.AsSpan(_count));//    拷 size 字节进抽屉
                _count += size;  //    data 窗口往后挪 size          // 剩下的下次继续
                //data 没了才结束
                data = data[size..];
                Decode(frames); // // 立刻解码，抽走完整帧、腾出空间
            }
            //buffer 是攒字节的原料池（跨批次记忆半帧），frames 是装成品的筐；Decode(frames) 从池里加工出完整帧、只往筐里 Add。池子保证半包能拼上，筐子保证上层拿到的都是整帧
            return frames;
        }

        /*
         * 从缓冲区里解出所有完整帧，剩下的半帧挪到缓冲区开头
         * Update KUn  优化  切出完整一帧数据 为了TCP 粘包等情况彻底杜绝
         */
        private void Decode(List<byte[]> frames)   // frames：用来装这次切出的完整帧；处理的是解码器缓冲区 _buffer 里的 _count 个字节
        {

            int position = 0; // 已处理到的位置（相对 _buffer 开头，position 之前的都处理完了）

            while (true)  // 一直切，直到数据不够（半帧/没帧头）才 break
            {
                //_count - position == 0   →   position == _count  也就是游标走到了有效数据的末尾——所有字节都处理完了，没有剩余
                var rest = _buffer.AsSpan(position, _count - position); // rest = 还没处理的那段：从 position 开始，共 _count - position 个字节   _count 是有效数据的总长  position 是已经处理掉的字节数
                // 1. 找帧头    server.Framing = FrameFormat.Galaxis;  已经定义了帧头
                int head = rest.IndexOf(_format.Head);

                #region   抛弃没有头粘包的数据包  有别的程序/工具错连了这个端口，发了乱数据（比如有人 telnet 上来乱敲键盘） 
                if (head < 0)    // 一个帧头都没有   有别的程序/工具错连了这个端口，发了乱数据（比如有人 telnet 上来乱敲键盘） 
                {
                    // 没有帧头：全部丢弃，只保留末尾可能是帧头前半截的字节
                    //补充 留了一手 如果这堆字节的末尾恰好是一个孤零零的(0x CD 0x 20) CD，它可能是下一帧帧头的前半截（后半截 20 在下一批数据里）——所以末尾最多保留 1 字节，等下一批到了接着拼
                    // 写了个通用公式 哈  现在举例的 协议帧头是2字节    所以int keep = Math.Min(1, rest.Length);值是这样  为了适配以后帧头更长的  或者rest 是null的
                    int keep = Math.Min(_format.Head.Length - 1, rest.Length);

                    Reject(rest[..^keep], "没有帧头的杂乱数据"); // 除最后 keep 个外，其余当垃圾丢弃（记录 FrameRejected）
                    position = _count - keep;  // 标记：只保留末尾 keep 个，其余都算已处理  有效数据只保存 从keep 开始的
                    break;
                }
                #endregion

                #region    取出完整帧头的数据包
                if (head > 0)
                {
                    Reject(rest[..head], "帧头之前的杂乱数据");
                    position += head;
                    rest = rest[head..];
                }
                #endregion

                #region   不是完成帧的等待 
                // 2. 读长度字段 连"帧头+长度字段"的字节都不够
                if (rest.Length < _format.HeaderLength)
                {
                    break; // 长度字段还没收全，等后续数据
                }
                #endregion

                #region  防止 这种CD 20 | FF FF | CD 20 | 00 0E   防止乱码 串口转 TCP 网关插入了乱码 常见类问题避免
                //帧头 2 + 长度 2 + 数据 43 + CRC 2 + 帧尾 2 = 51     0, 51  →  00 33  →  大端 0x0033  →  51
                int length = _format.ReadLength(rest); // 按大端读长度字段，得到整帧应有长度（如 51）  就是读长度

                //最小长度写的 头帧 + Crc16 + 尾帧
                if (length < _format.MinLength || length > _format.MaxLength)
                {
                    Reject(rest[..1], $"长度字段 {length} 不合理");
                    position += 1;
                    continue;
                }
                #endregion

                #region 比对当前包 和 包中告诉咱们的包的长度匹配不  不匹配的 跳出
                if (rest.Length < length)
                {
                    break; // 半帧，等后续数据
                }
                #endregion

                #region 校验CRC 16Modebus的校验值对不对
                // 3. 整帧校验
                var frame = rest[..length];
                string error = _format.Check(frame);
               

                if (error == null)
                {
                    // 校验全部通过（帧头、长度、帧尾、CRC 都对）：这是完整且完好的帧
                    frames.Add(frame.ToArray()); // 复制一份交出去（缓冲区马上要复用）
                    position += length;
                }

                else if (_format.TailMatches(frame))
                {
                    // 校验失败，但按长度字段切出来的末尾正好是帧尾 02 BA
                    // → 帧边界可信（长度字段没骗人，这一帧确实这么长），只是内容坏了（如 CRC 错）
                    Reject(frame, error); // 帧边界可信，只是内容（校验）有问题，整帧丢弃  // 整帧丢弃并记日志（坏帧没救，不浪费字节）
                    position += length;
                }
                else
                {
                    // 校验失败，帧尾位置也对不上
                    // → 边界不可信：这个"帧头"或"长度"可能是假的（数据里碰巧的 CD 20，或长度字段损坏）
                    Reject(rest[..1], error); // 边界不可信，只挪一个字节继续找
                    position += 1;
                    // 不按 length 大步跳，防止把藏在后面的好帧一起吞掉
                }
                #endregion
            }

            // 4. 剩下的半帧挪到开头
            _count -= position;

            //上一完整帧完事_count 和 position 都是0   position是已经消耗的
            if (_count > 0 && position > 0)
            {
                //源数组 _buffer 从解码器的残留缓冲区里取数据
                //源起始位置   position 从 position 开始取，这里正好是还没处理的半帧的起点
                //目标数组    _buffer 仍然写回这个缓冲区
                //目标起始位置  0   写到数组开头
                //复制字节数   _count 复制剩下没处理的字节数
                Buffer.BlockCopy(_buffer, position, _buffer, 0, _count);
            }
        }

        /*
         * 通知丢弃的数据
         */
        private void Reject(ReadOnlySpan<byte> data, string reason)
        {
            if (data.Length > 0)
            {
                Rejected?.Invoke(this, new() { Data = data.ToArray(), Reason = reason });
            }
        }
    }
}
