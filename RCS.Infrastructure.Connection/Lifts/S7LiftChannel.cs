using Kean.Domain.Device.Protocols;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection.Lifts
{
    /// <summary>
    /// shk：S7（OPC UA）提升机通道：按字节地址写单字节节点 "{DB}.{基址+偏移},b,1"，值为 byte[1]（2026-12-18 用户已在现场验证可用）。
    /// shk：基址、DB 号取自设备参数 writeTag（如 "DB1.226,b,16"）；读状态用 readTag 整块读 DB2。
    /// shk：命令体 = 在一次请求里写字节 1~7（7 个单字节节点）；成功后调用方再单独写头字节 1，保证 PLC 看到头 1 时命令体已经写好。
    /// </summary>
    public sealed class S7LiftChannel : ILiftChannel
    {
        private readonly IOpcTagIo _io;
        private readonly string _server;
        private readonly string _db;
        private readonly int _base;
        private readonly string _readTag;

        /// <param name="io">OPC 标签读写</param>
        /// <param name="server">OPC 连接名（设备参数 server，如 "S7 connection_1"）</param>
        /// <param name="writeTag">设备参数 writeTag（DB1 整块标签，如 "DB1.226,b,16"）</param>
        /// <param name="readTag">设备参数 readTag（DB2 整块标签，如 "DB2.226,b,16"）</param>
        public S7LiftChannel(IOpcTagIo io, string server, string writeTag, string readTag)
        {
            _io = io ?? throw new ArgumentNullException(nameof(io));
            _server = string.IsNullOrEmpty(server) ? throw new ArgumentException("提升机缺少设备参数 server", nameof(server)) : server;
            _readTag = string.IsNullOrEmpty(readTag) ? throw new ArgumentException("提升机缺少设备参数 readTag", nameof(readTag)) : readTag;
            (_db, _base) = ParseTag(writeTag);
        }

        /// <summary>shk：解析 "DB1.226,b,16" → ("DB1", 226)；格式不对抛异常</summary>
        public static (string Db, int Base) ParseTag(string tag)
        {
            var dot = tag?.IndexOf('.') ?? -1;
            var comma = tag?.IndexOf(',') ?? -1;
            if (dot <= 0 || comma <= dot + 1
                || !int.TryParse(tag.AsSpan(dot + 1, comma - dot - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            {
                throw new ArgumentException($"提升机 writeTag 格式应为 DB号.起始字节,b,长度，实际 {tag}", nameof(tag));
            }
            return (tag[..dot], start);
        }

        /// <summary>shk：DB1 第 offset 字节的单字节标签，如 "DB1.234,b,1"</summary>
        public string ByteTag(int offset) => $"{_db}.{_base + offset},b,1";

        public Task WriteHeadAsync(byte value, CancellationToken ct = default) =>
            WriteByteAsync(ElevatorProtocol.HeadOffset, value, ct);

        public Task WriteCommandBodyAsync(ElevatorCommand command, int taskNo, uint target, CancellationToken ct = default)
        {
            var body = ElevatorProtocol.EncodeCommandBody(command, taskNo, target);
            var tags = new List<KeyValuePair<string, byte[]>>(body.Length);
            for (var i = 0; i < body.Length; i++)
            {
                tags.Add(new(ByteTag(ElevatorProtocol.CommandBodyOffset + i), [body[i]]));
            }
            return _io.WriteTagsAsync(_server, tags, ct);
        }

        public Task WriteEntryDoneAsync(CancellationToken ct = default) =>
            WriteByteAsync(ElevatorProtocol.EntryDoneOffset, ElevatorProtocol.EntryDoneValue, ct);

        public Task WriteExitDoneAsync(CancellationToken ct = default) =>
            WriteByteAsync(ElevatorProtocol.ExitDoneOffset, ElevatorProtocol.ExitDoneValue, ct);

        public async Task<(bool EntryDone, bool ExitDone)> ReadDoneAsync(CancellationToken ct = default)
        {
            var data = await _io.ReadTagAsync(_server, $"{_db}.{_base + ElevatorProtocol.EntryDoneOffset},b,2", ct).ConfigureAwait(false);
            return data is { Length: >= 2 } ? (data[0] == ElevatorProtocol.EntryDoneValue, data[1] == ElevatorProtocol.ExitDoneValue)
                : throw new InvalidOperationException("提升机 DB1 字节 8、9 读出来是空的");
        }

        public Task ClearDoneAsync(CancellationToken ct = default) =>
            _io.WriteTagsAsync(_server, [new(ByteTag(ElevatorProtocol.EntryDoneOffset), [0]), new(ByteTag(ElevatorProtocol.ExitDoneOffset), [0])], ct);

        public async Task<ElevatorStatus> ReadStatusAsync(CancellationToken ct = default)
        {
            var data = await _io.ReadTagAsync(_server, _readTag, ct).ConfigureAwait(false);
            return ElevatorProtocol.Decode(data)
                ?? throw new InvalidOperationException($"提升机 DB2（{_readTag}）读到的报文为空或不足 9 字节");
        }

        private Task WriteByteAsync(int offset, byte value, CancellationToken ct) =>
            _io.WriteTagsAsync(_server, [new(ByteTag(offset), [value])], ct);
    }
}
