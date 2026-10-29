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
            var frames = new List<byte[]>();
            while (data.Length > 0)
            {
                // 缓冲区装不下时分批处理：每批处理完，剩余半帧一定小于一帧上限，所以一定能腾出空间
                int size = Math.Min(data.Length, _buffer.Length - _count);
                data[..size].CopyTo(_buffer.AsSpan(_count));
                _count += size;
                data = data[size..];
                Decode(frames);
            }
            return frames;
        }

        /*
         * 从缓冲区里解出所有完整帧，剩下的半帧挪到缓冲区开头
         */
        private void Decode(List<byte[]> frames)
        {
            int position = 0; // 已处理到的位置
            while (true)
            {
                var rest = _buffer.AsSpan(position, _count - position);
                // 1. 找帧头
                int head = rest.IndexOf(_format.Head);
                if (head < 0)
                {
                    // 没有帧头：全部丢弃，只保留末尾可能是帧头前半截的字节
                    int keep = Math.Min(_format.Head.Length - 1, rest.Length);
                    Reject(rest[..^keep], "没有帧头的杂乱数据");
                    position = _count - keep;
                    break;
                }
                if (head > 0)
                {
                    Reject(rest[..head], "帧头之前的杂乱数据");
                    position += head;
                    rest = rest[head..];
                }
                // 2. 读长度字段
                if (rest.Length < _format.HeaderLength)
                {
                    break; // 长度字段还没收全，等后续数据
                }
                int length = _format.ReadLength(rest);
                if (length < _format.MinLength || length > _format.MaxLength)
                {
                    Reject(rest[..1], $"长度字段 {length} 不合理");
                    position += 1;
                    continue;
                }
                if (rest.Length < length)
                {
                    break; // 半帧，等后续数据
                }
                // 3. 整帧校验
                var frame = rest[..length];
                string error = _format.Check(frame);
                if (error == null)
                {
                    frames.Add(frame.ToArray());
                    position += length;
                }
                else if (_format.TailMatches(frame))
                {
                    Reject(frame, error); // 帧边界可信，只是内容（校验）有问题，整帧丢弃
                    position += length;
                }
                else
                {
                    Reject(rest[..1], error); // 边界不可信，只挪一个字节继续找
                    position += 1;
                }
            }
            // 4. 剩下的半帧挪到开头
            _count -= position;
            if (_count > 0 && position > 0)
            {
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
