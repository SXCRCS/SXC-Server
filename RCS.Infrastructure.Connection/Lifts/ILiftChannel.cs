using Kean.Domain.Device.Protocols;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection.Lifts
{
    /// <summary>
    /// shk：提升机 PLC 通道（一台提升机一个）：把"写头字节 / 写命令 / 写 5 / 写 6 / 读状态"变成具体地址读写。
    /// shk：只按字段写（每次只写本次要改的字节），不整块写 DB1。设计见 docs/提升机换层重构设计.md 第三、七节。
    /// </summary>
    public interface ILiftChannel
    {
        /// <summary>shk：只写 DB1 头字节（字节 0）：1 命令 / 2 应答 / 0、4 复位</summary>
        Task WriteHeadAsync(byte value, CancellationToken ct = default);

        /// <summary>shk：写命令体字节 1~7（指令、任务号、目标层间线设备号）；写成功后再用 WriteHeadAsync 把头写成 1，提升机才动作</summary>
        Task WriteCommandBodyAsync(ElevatorCommand command, int taskNo, uint target, CancellationToken ct = default);

        /// <summary>shk：只写字节 8 = 5（入车完成）</summary>
        Task WriteEntryDoneAsync(CancellationToken ct = default);

        /// <summary>shk：只写字节 9 = 6（出车完成）</summary>
        Task WriteExitDoneAsync(CancellationToken ct = default);

        /// <summary>DB1 里还留着的 5、6（字节 8、9）：6 提升机收到后会自己清掉两个</summary>
        Task<(bool EntryDone, bool ExitDone)> ReadDoneAsync(CancellationToken ct = default);

        /// <summary>清掉字节 8、9</summary>
        Task ClearDoneAsync(CancellationToken ct = default);

        /// <summary>shk：读 DB2 并解码；读不到 / 报文不够长抛异常</summary>
        Task<ElevatorStatus> ReadStatusAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// shk：按 OPC 标签读写字节（S7 标签如 "DB1.227,b,1"）。由 SiemensPlcConnection 实现；测试用假实现记录写了哪些标签。
    /// </summary>
    public interface IOpcTagIo
    {
        /// <summary>shk：一次请求写多个标签（每个标签一个字节数组），全部成功才返回</summary>
        Task WriteTagsAsync(string server, IReadOnlyList<KeyValuePair<string, byte[]>> tags, CancellationToken ct = default);

        /// <summary>shk：读一个标签（字节数组）</summary>
        Task<byte[]> ReadTagAsync(string server, string tag, CancellationToken ct = default);
    }
}
