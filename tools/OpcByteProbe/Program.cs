// shk：提升机 OPC 单字节节点探测（重构第一步：确认能否按字节地址读写）。
//
// 用法（在能连上现场 OPC 服务器的机器上运行）：
//   dotnet run --project tools/OpcByteProbe -- <opc地址> <连接名> <DB1基址> <DB2基址> [--write-same]
// 例：
//   dotnet run --project tools/OpcByteProbe -- opc.tcp://192.168.1.212:55101 "S7 connection_1" 226 226
//
// 默认只读，不写任何东西：
//   1. 读 DB2.{基址},b,16 和 DB1.{基址},b,16（整块，和现在服务的写法一样，作对照）
//   2. 读 DB1.{基址},b,1、DB1.{基址+8},b,1、DB1.{基址+9},b,1（单字节数组节点）
//   3. 读 DB1.{基址},b（单字节标量节点）
//   并打印每个节点读出的 .NET 类型和值，看单字节是否与整块里对应字节一致。
// 加 --write-same：把头字节读出的原值原样写回一次（PLC 数据不变），验证单字节节点能写；
//   写后再读整块，确认其它字节没变。只在不影响生产时用。

using Kean.Infrastructure.Network;

const int NS = 3;

if (args.Length < 4)
{
    Console.WriteLine("用法：OpcByteProbe <opc地址> <连接名> <DB1基址> <DB2基址> [--write-same]");
    return 2;
}
var url = args[0];
var server = args[1];
var db1 = int.Parse(args[2]);
var db2 = int.Parse(args[3]);
var writeSame = args.Contains("--write-same");

string Node(string tag) => $"ns={NS};s={server}.{tag}";
string Show(object v) => v switch
{
    null => "null",
    byte[] b => $"byte[{b.Length}] {BitConverter.ToString(b)}",
    Array a => $"{a.GetType().Name}[{a.Length}] {string.Join(",", a.Cast<object>())}",
    _ => $"{v.GetType().Name} {v}"
};

using var client = new OpcUaClient(url, reconnectPeriod: 0);
Exception connectError = null;
client.ConnectFail += (_, e) => connectError = e.Exception;
Console.WriteLine($"连接 {url} ……");
await client.Connect();
if (!client.Connected)
{
    Console.WriteLine($"连接失败：{connectError?.Message}");
    return 1;
}

async Task<object> TryRead(string tag)
{
    try
    {
        var v = await client.ReadNode<object>(Node(tag));
        Console.WriteLine($"  读 {tag,-18} → {Show(v)}");
        return v;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  读 {tag,-18} → 失败：{ex.GetBaseException().Message}");
        return null;
    }
}

Console.WriteLine("一、整块（对照）");
await TryRead($"DB2.{db2},b,16");
var before = await TryRead($"DB1.{db1},b,16") as byte[];

Console.WriteLine("二、单字节数组节点 ,b,1");
var head = await TryRead($"DB1.{db1},b,1");
await TryRead($"DB1.{db1 + 8},b,1");
await TryRead($"DB1.{db1 + 9},b,1");

Console.WriteLine("三、单字节标量节点 ,b");
var headScalar = await TryRead($"DB1.{db1},b");

if (before != null)
{
    Console.WriteLine($"对照：整块 字节0={before[0]} 字节8={before[8]} 字节9={before[9]}");
}

if (writeSame)
{
    Console.WriteLine("四、把头字节原值写回（--write-same）");
    async Task TryWrite<T>(string tag, T value)
    {
        try
        {
            await client.WriteNode(Node(tag), value);
            Console.WriteLine($"  写 {tag,-18} ← {Show(value)} 成功");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  写 {tag,-18} ← {Show(value)} 失败：{ex.GetBaseException().Message}");
        }
    }
    if (head is byte[] hb && hb.Length == 1)
    {
        await TryWrite($"DB1.{db1},b,1", new[] { hb[0] });
    }
    if (headScalar is byte hs)
    {
        await TryWrite($"DB1.{db1},b", hs);
    }
    var after = await TryRead($"DB1.{db1},b,16") as byte[];
    if (before != null && after != null)
    {
        Console.WriteLine(before.SequenceEqual(after) ? "整块前后一致（其它字节未被改动）" : "注意：整块前后不一致（可能是 PLC 同时改了，或写入影响了其它字节）");
    }
}

await client.Disconnect();
return 0;
