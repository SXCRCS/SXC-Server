// dotnet run --project tests/Lift.Tests
// 提升机换层重构的测试：协议层编解码（对照协议表）。不连 PLC、不写数据库。
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Protocols;
using Kean.Infrastructure.Connection.Lifts;

static void Check(bool ok, string what)
{
    if (!ok) throw new InvalidOperationException("未通过 " + what);
    Console.WriteLine("通过 " + what);
}

if (args is ["rule"]) { await LiftRuleTests.RunAsync(Check); return; }   // 只跑换层规则这一组
if (args is ["round6-4"]) { foreach (var run in SixthRound4Tests.Cases(Check)) try { await run(); } catch (InvalidOperationException ex) { Console.WriteLine(ex.Message); } return; }   // 只跑第六轮第 4 轮这一组

// ---------- 协议层：DB1 命令体 ----------
var body = ElevatorProtocol.EncodeCommandBody(ElevatorCommand.Pickup, 0x1234, 12031);
Check(body.Length == 7 && ElevatorProtocol.CommandBodyOffset == 1, "命令体为字节 1~7");
Check(body[0] == 2, "取车指令 = 2");
Check(body[1] == 0x12 && body[2] == 0x34, "任务号大端 Int16");
Check(body[3] == 0 && body[4] == 0 && body[5] == 0x2E && body[6] == 0xFF, "目标设备 12031 大端 DInt");
Check(ElevatorProtocol.EncodeCommandBody(ElevatorCommand.Send, 1, 112034)[0] == 3, "送车指令 = 3");
Check(ElevatorProtocol.HeadOffset == 0 && ElevatorProtocol.EntryDoneOffset == 8 && ElevatorProtocol.ExitDoneOffset == 9, "头 0、入车完成 8、出车完成 9");
Check(ElevatorProtocol.HeadCommand == 1 && ElevatorProtocol.HeadAck == 2 && ElevatorProtocol.HeadReset == 4 && ElevatorProtocol.HeadClear == 0, "头字节取值 1 / 2 / 4 / 0");
Check(ElevatorProtocol.EntryDoneValue == 5 && ElevatorProtocol.ExitDoneValue == 6, "入车完成 5、出车完成 6");
bool Throws(Action a) { try { a(); return false; } catch (ArgumentOutOfRangeException) { return true; } }
Check(Throws(() => ElevatorProtocol.EncodeCommandBody(ElevatorCommand.Pickup, 0, 1))
      && Throws(() => ElevatorProtocol.EncodeCommandBody(ElevatorCommand.Pickup, 30001, 1))
      && Throws(() => ElevatorProtocol.EncodeCommandBody((ElevatorCommand)5, 1, 1)), "任务号越界 / 非法指令拒绝编码");

// ---------- 协议层：DB2 解码 ----------
byte[] Db2(byte state, int taskNo, int layer, byte sensor) =>
    [1, state, (byte)(taskNo >> 8), (byte)taskNo, (byte)(layer >> 24), (byte)(layer >> 16), (byte)(layer >> 8), (byte)layer, sensor, 0, 0, 0, 0, 0, 0, 0];
var s = ElevatorProtocol.Decode(Db2(2, 300, 11, 0b0110));
Check(s.Completed && s.TaskNo == 300 && s.Layer == 11 && s.IsCompleted(300) && !s.IsCompleted(301), "解码完成状态、任务号、层号");
Check(!s.CabinOccupied && s.AtFloor && s.AllowEnter && !s.AllowExit, "解码开关位 .0~.3");
Check(ElevatorProtocol.Decode(Db2(0, 1, 3, 0b0110)).EntryReady(3), "进车门控：空闲 + 停在本层 + 无物 + 到位 + 允许进车");
Check(!ElevatorProtocol.Decode(Db2(0, 1, 3, 0b0110)).EntryReady(4), "提升机停在别的层：到位、允许进车也不能进");
Check(!ElevatorProtocol.Decode(Db2(1, 1, 3, 0b0110)).EntryReady(3), "执行中不能进车");
Check(!ElevatorProtocol.Decode(Db2(0, 1, 3, 0b0111)).EntryReady(3), "轿厢有物不能进车");
Check(ElevatorProtocol.Decode(Db2(1, 1, 3, 0b1011)).ExitReady(3) && !ElevatorProtocol.Decode(Db2(0, 1, 3, 0b0011)).ExitReady(3), "出车门控：停在本层 + 到位 + 允许出车");
Check(!ElevatorProtocol.Decode(Db2(0, 1, 3, 0b1011)).ExitReady(4), "提升机停在别的层：到位、允许出车也不能出");
Check(ElevatorProtocol.Decode(Db2(150, 1, 3, 0)).Faulted && !ElevatorProtocol.Decode(Db2(2, 1, 3, 0)).Faulted, "状态 > 2 为故障");
Check(ElevatorProtocol.Decode(new byte[8]) == null, "数据不够返回 null");

// ---------- 驱动：只解码，不编码 ----------
var driver = new Kean.Domain.Device.Drivers.ElevatorStandardDriver(null);
var data = await driver.DecodeInput((Kean.Domain.Device.Models.Device)null, Db2(150, 7, 5, 1));
Check(data.State == DeviceState.Error && data.Error == 150 && data.Loaded == 1 && data.Instruction == 7, "驱动用协议层解码给监控");
Check((await driver.EncodeOutput((Kean.Domain.Device.Models.Device)null, null, InstructionHeader.Reset)).Length == 0, "驱动不编码命令（空报文不写）");

// ---------- 第 2 步：S7 通道按字节地址写 ----------
var plc = new FakePlc(226);
var ch = new S7LiftChannel(plc, "S7 connection_1", "DB1.226,b,16", "DB2.226,b,16");
Check(S7LiftChannel.ParseTag("DB1.274,b,16") == ("DB1", 274) && ch.ByteTag(9) == "DB1.235,b,1", "解析 writeTag、单字节标签 DB1.{基址+偏移},b,1");
Check(ThrowsArg(() => S7LiftChannel.ParseTag("DB1,b,16")), "writeTag 格式不对拒绝");
plc.Db1[8] = 5; plc.Db1[9] = 6;
await ch.WriteCommandBodyAsync(ElevatorCommand.Pickup, 300, 12031);
await ch.WriteHeadAsync(1);
Check(plc.Requests.Count == 2 && plc.Requests[0].Count == 7 && plc.Requests[1].Count == 1, "命令 = 一次写 7 个单字节 + 再单独写头");
Check(plc.Requests[0].Select(t => t.Offset).SequenceEqual(new[] { 1, 2, 3, 4, 5, 6, 7 }) && plc.Requests[1][0] == (0, (byte)1), "先写字节 1~7，后写头 1");
Check(plc.Db1[1] == 2 && plc.Db1[2] == 1 && plc.Db1[3] == 44 && plc.Db1[6] == 0x2E && plc.Db1[7] == 0xFF && plc.Db1[8] == 5 && plc.Db1[9] == 6, "命令字节正确，字节 8、9 不动");
plc.Clear();
await ch.WriteHeadAsync(2); await ch.WriteEntryDoneAsync(); await ch.WriteExitDoneAsync();
Check(plc.Flat() == "0=2|8=5|9=6" && plc.Requests.All(r => r.Count == 1), "应答只写头、5 只写字节 8、6 只写字节 9");
plc.SetDb2(2, 300, 3, 0b0110);
var st = await ch.ReadStatusAsync();
Check(st.IsCompleted(300) && st.Layer == 3 && plc.Reads.Last() == "DB2.226,b,16", "读状态整块读 DB2 并解码");

// ---------- 第 3 步：提升机服务的单步 ----------
plc = new FakePlc(226);
var svc = NewService(plc);
Check(!(await svc.SendPickupAsync("15009", 1, 1)).Ok, "没配的提升机返回失败");
Check(!(await svc.SendPickupAsync("15001", 7, 1)).Ok && plc.Requests.Count == 0, "没配 conveyor{层} 返回失败、不写");
Check((await svc.GetTargetAsync("15001", 2)) == (true, 22031u), "取层间线设备号 conveyor{层}");
Check((await svc.SendPickupAsync("15001", 1, 11)).Ok && plc.Flat() == "1=2|2=0|3=11|4=0|5=0|6=46|7=255|0=1", "取车：字节 1~7 + 头 1");
plc.Clear();
plc.SetDb2(2, 11, 1, 0b0110);
plc.OnHead = v => { if (v == 2) plc.SetDb2(0, 11, 1, 0b0110); };   // 模拟 PLC：收到应答回空闲
Check((await svc.WaitEntryReadyAsync("15001", 1, 11)).Ok && plc.Flat() == "0=2", "等进车：取车完成先应答（只写头 2），空闲 + 无物 + 到位 + 允许进车后返回");
plc.Clear();
plc.SetDb2(0, 11, 1, 0b0111);
Check((await svc.EntryDoneAndSendAsync("15001", 2, 12)).Ok && plc.Flat() == "8=5|1=3|2=0|3=12|4=0|5=0|6=86|7=15|0=1", "进车完成并送车：先写 8=5，再写送车命令、头 1");
plc.Clear();
plc.SetDb2(150, 12, 1, 0b0001);
var fault = await svc.WaitExitReadyAsync("15001", 2, 12);
Check(!fault.Ok && fault.Fault == 150 && plc.Requests.Count == 0, "等出车：提升机故障立即返回故障码，不写");
plc.SetDb2(2, 12, 2, 0b1011);
plc.OnHead = v => { if (v == 2) plc.SetDb2(0, 12, 2, 0b1011); };
Check((await svc.WaitExitReadyAsync("15001", 2, 12)).Ok && plc.Flat() == "0=2", "等出车：送车完成先应答，到位 + 允许出车后返回");
plc.Clear();
Check((await svc.ExitDoneAsync("15001")).Ok && plc.Flat() == "9=6", "出车完成：只写字节 9 = 6");
plc.Clear();
Check((await svc.ResetAsync("15001")).Ok && plc.Flat() == "0=0|0=4", "复位：只写头字节，先 0 后 4");
plc.Clear();
Check((await svc.ResendAsync("15001", ElevatorCommand.Send, 12, 22031)).Ok && plc.Flat() == "1=3|2=0|3=12|4=0|5=0|6=86|7=15|0=1", "重发：同一命令、同一任务号重写字节 1~7、头 1");
plc.Clear();
plc.SetDb2(1, 12, 1, 0);
using (var cts = new CancellationTokenSource(50))
{
    var cancelled = await svc.WaitEntryReadyAsync("15001", 1, 12, cts.Token);
    Check(!cancelled.Ok && cancelled.Fault == 0 && plc.Requests.Count == 0, "等待没有超时，只随取消结束");
}
plc.SetDb2(0, 11, 2, 0b0110);
using (var cts = new CancellationTokenSource(50))
    Check(!(await svc.WaitEntryReadyAsync("15001", 1, 13, cts.Token)).Ok, "等进车：提升机空闲停在 2 层、允许进车，1 层的车要接着等");
plc.SetDb2(0, 13, 1, 0b0110);
Check((await svc.WaitEntryReadyAsync("15001", 1, 13)).Ok, "等进车：提升机到了 1 层才放车");
plc.Clear();
plc.SetDb2(0, 11, 1, 0b0111);
var full = await svc.SendPickupAsync("15001", 1, 14);
Check(!full.Ok && !full.MaybeSent && full.Reason.Contains("轿厢里还有") && plc.Requests.Count == 0, "取车：提升机空闲但轿厢里还有东西，不叫走，之后自动再试");
plc.FailWrites = true;
Check(!(await svc.ExitDoneAsync("15001")).Ok, "写失败返回失败（不抛）");


// ---------- 第 7 步：三个场景（假 PLC 模拟器，按内核调用顺序走单步）----------
{
    var p = new FakePlc(226);
    var s7 = NewService(p);
    bool plcFault = false, unlocked = false;
    byte sensor = 0;
    p.SetDb2(0, 0, 1, 0b0110);
    // 模拟 PLC：头 1 = 执行命令（故障时报 150）；送车要求字节 8 = 5；头 2 = 应答回空闲；头 0 再 4 = 复位清故障；字节 9 = 6 = 解锁并自清 5、6
    byte lastHead = 0;
    p.OnWrite = (off, v) =>
    {
        if (off == 0)
        {
            if (v == 1)
            {
                int cmd = p.Db1[1], no = (p.Db1[2] << 8) | p.Db1[3];
                if (plcFault) p.SetDb2(150, no, p.Db2[7], sensor);
                else if (cmd == 2) { sensor = 0b0110; p.SetDb2(2, no, 1, sensor); unlocked = false; }
                else if (cmd == 3 && p.Db1[8] == 5) { sensor = 0b1011; p.SetDb2(2, no, 2, sensor); }
            }
            else if (v == 2) p.SetDb2(0, p.Db2[3], p.Db2[7], sensor);
            else if (v == 4 && lastHead == 0) { plcFault = false; p.SetDb2(0, 0, p.Db2[7], sensor); }
            lastHead = v;
        }
        else if (off == 9 && v == 6) { p.Db1[8] = 0; p.Db1[9] = 0; unlocked = true; }
    };
    void CarIn() { sensor |= 0b0001; p.SetDb2(p.Db2[1], (p.Db2[2] << 8) | p.Db2[3], p.Db2[7], sensor); }
    void CarOut() { sensor &= 0b1110; p.SetDb2(p.Db2[1], (p.Db2[2] << 8) | p.Db2[3], p.Db2[7], sensor); }

    // 场景 1：正常换层 1 层 → 2 层
    p.Clear();
    Check((await s7.SendPickupAsync("15001", 1, 21)).Ok, "场景 1 正常换层：路线开始即下发取车");
    Check((await s7.WaitEntryReadyAsync("15001", 1, 21)).Ok, "场景 1：车到层间线，取车完成已应答、进车门控满足");
    CarIn();
    Check((await s7.EntryDoneAndSendAsync("15001", 2, 22)).Ok, "场景 1：车进轿厢，写 5 并送车");
    Check((await s7.WaitExitReadyAsync("15001", 2, 22)).Ok, "场景 1：送车完成已应答、出车门控满足");
    CarOut();
    Check((await s7.ExitDoneAsync("15001")).Ok && unlocked, "场景 1：车离开层间线，写 6，提升机解锁");
    Check(p.Flat() == "1=2|2=0|3=21|4=0|5=0|6=46|7=255|0=1|0=2|8=5|1=3|2=0|3=22|4=0|5=0|6=86|7=15|0=1|0=2|9=6",
        "场景 1：DB1 只写了 取车(1~7,头1) → 应答(头2) → 5(字节8) → 送车(1~7,头1) → 应答(头2) → 6(字节9)");

    // 场景 2：取消（车未进轿厢时写 6）
    p.Clear();
    Check((await s7.SendPickupAsync("15001", 1, 23)).Ok && !unlocked, "场景 2 取消：取车已下发，提升机锁定等车");
    Check((await s7.ExitDoneAsync("15001")).Ok && unlocked, "场景 2：路线在进轿厢前取消，车停稳后写 6 解锁");
    Check(p.Flat() == "1=2|2=0|3=23|4=0|5=0|6=46|7=255|0=1|9=6" && p.Requests.All(r => r.All(t => t.Offset != 8)), "场景 2：只写取车和字节 9 = 6，不写 5");

    // 场景 2 之后的下一单：提升机还停在 23 的"完成"，先应答再取车
    p.Clear();
    Check(p.Db2[1] == 2 && (await s7.SendPickupAsync("15001", 1, 25)).Ok && p.Flat() == "0=2|1=2|2=0|3=25|4=0|5=0|6=46|7=255|0=1", "取消后下一单：先应答残留的完成，再下发取车");
    Check((await s7.WaitEntryReadyAsync("15001", 1, 25)).Ok, "取消后下一单：取车完成，进车门控通过");

    // 场景 3：提升机故障 → 复位 → 人工重发（同一任务号）
    p.Clear();
    plcFault = true;
    Check((await s7.SendPickupAsync("15001", 1, 24)).Ok, "场景 3 复位后重发：取车已下发");
    var f3 = await s7.WaitEntryReadyAsync("15001", 1, 24);
    Check(!f3.Ok && f3.Fault == 150, "场景 3：提升机报故障 150，等进车返回故障（执行器标行、稍后再等）");
    p.Clear();
    Check((await s7.ResetAsync("15001")).Ok && p.Flat() == "0=0|0=4" && p.Db2[1] == 0, "场景 3：复位只写头 0、4，故障清除");
    p.Clear();
    Check((await s7.ResendAsync("15001", ElevatorCommand.Pickup, 24, 12031)).Ok && p.Flat() == "1=2|2=0|3=24|4=0|5=0|6=46|7=255|0=1", "场景 3：人工重发取车，同一任务号 24");
    Check((await s7.WaitEntryReadyAsync("15001", 1, 24)).Ok, "场景 3：重发后取车完成，再等进车门控通过，换层继续");
}

// ---------- 和协议逐条对照（2026-12-23 评审）----------
{
    static async Task<bool> Soon(Task t) => await Task.WhenAny(t, Task.Delay(300)) == t;
    // 协议第 2 步：任务号一致的取车完成才算数。提升机本来就空闲停在这一层、允许进车，这时的信号是上一单留下的
    var p = new FakePlc(226);
    var s8 = NewService(p);
    p.SetDb2(0, 40, 1, 0b0110);
    await s8.SendPickupAsync("15001", 1, 41);
    var wait = s8.WaitEntryReadyAsync("15001", 1, 41);
    Check(!await Soon(wait), "等进车：提升机还没收下这次取车，本来就停在这一层、允许进车也不能进");
    p.OnHead = v => { if (v == 2) p.SetDb2(0, 0, 1, 0b0110); };   // 应答后任务号清 0 的提升机也要认
    p.SetDb2(2, 41, 1, 0b0110);
    Check(await Soon(wait) && wait.Result.Ok, "等进车：取车完成、应答过以后放车，应答后任务号清 0 也认");
    p.OnHead = _ => { };
    p.SetDb2(1, 42, 2, 0b1011);
    var exit = s8.WaitExitReadyAsync("15001", 2, 42);
    Check(!await Soon(exit), "等出车：送车还在执行，没报完成、没应答过不能出");
    p.SetDb2(2, 42, 2, 0b1011);
    Check(await Soon(exit) && exit.Result.Ok, "等出车：送车完成并应答过再出");

    // 协议末尾的提醒：写完 6 马上又下发取车。等提升机把 6 收走（自己清 0）再写
    p = new FakePlc(226);
    s8 = NewService(p);
    p.SetDb2(0, 0, 1, 0b0110);
    await s8.ExitDoneAsync("15001");
    var next = s8.SendPickupAsync("15001", 1, 43);
    Check(!await Soon(next) && p.Flat() == "9=6", "写完 6 马上取车：提升机还没收走 6 就先不写取车");
    p.Db1[8] = p.Db1[9] = 0;
    Check(await Soon(next) && next.Result.Ok && p.Flat().StartsWith("9=6|1=2") && p.Flat().EndsWith("|0=1"), "写完 6 马上取车：6 被收走后再下发");
    p.Db1[9] = 6; p.Clear();
    Check((await s8.SendPickupAsync("15001", 1, 44)).Ok && p.Flat().StartsWith("8=0|9=0|1=2"), "写完 6 马上取车：3 秒还在，由调度清掉再下发");

    // 上一单取车被取消时提升机还在路上：等它做完、应答了再下发，不然新取车会被它丢掉
    p = new FakePlc(226);
    s8 = NewService(p);
    p.OnWrite = (off, v) => { if (off == 9 && v == 6) p.Db1[9] = 0; };
    p.SetDb2(0, 0, 3, 0b0010);
    await s8.SendPickupAsync("15001", 2, 45);
    p.SetDb2(1, 45, 3, 0);
    await s8.ExitDoneAsync("15001");
    p.Clear();
    next = s8.SendPickupAsync("15001", 1, 46);
    Check(!await Soon(next) && p.Requests.Count == 0, "取消后下一单：提升机还在做上一单的取车，先不下发");
    p.OnHead = v => { if (v == 2) p.SetDb2(0, 45, 2, 0b0110); };
    p.SetDb2(2, 45, 2, 0b0110);
    Check(await Soon(next) && next.Result.Ok && p.Flat().StartsWith("0=2|1=2|2=0|3=46"), "取消后下一单：上一单做完、应答过，再下发");
    p.SetDb2(1, 2001, 2, 0); p.Clear();
    Check(await Soon(next = s8.SendPickupAsync("15001", 1, 47)) && next.Result.Ok, "提升机在做自己的托盘：照常下发，由它排队");

    // 没写出去和说不清要分开
    p = new FakePlc(226) { FailOffset = off => off == 3 };
    s8 = NewService(p);
    p.SetDb2(0, 0, 1, 0b0110);
    var half = await s8.SendPickupAsync("15001", 1, 48);
    p.FailOffset = off => off == 0;
    var unsure = await s8.SendPickupAsync("15001", 1, 48);
    Check(!half.Ok && !half.MaybeSent && !unsure.Ok && unsure.MaybeSent, "取车写失败：头字节还没写就出错 = 没下发，写头字节出错 = 说不清");
    p.FailOffset = _ => false; p.Clear();
    p.SetDb2(1, 48, 1, 0);
    Check((await s8.SendPickupAsync("15001", 1, 48)).Ok && p.Requests.Count == 0, "再写一次：提升机其实已经收下，不重复写");
    p.SetDb2(30, 0, 1, 0);
    var manual = await s8.SendPickupAsync("15001", 1, 49);
    Check(!manual.Ok && !manual.MaybeSent && manual.Fault == 30 && p.Requests.Count == 0, "取车时提升机在手动、故障：不下发，等它好了再写");
}

// ---------- 重启后接着换层（真实内核 + 车辆网关 + 提升机服务，假车、假 PLC、内存台账）----------
await RestartTests.RunAsync(Check);
await LiftRuleTests.RunAsync(Check);
foreach (var run in SixthRound4Tests.Cases(Check)) await run();   // 第六轮第 4 轮

Console.WriteLine("全部通过");

static LiftService NewService(FakePlc p) => new(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, new Dictionary<string, LiftService.Unit>
{
    ["15001"] = new("15001", new S7LiftChannel(p, "S7 connection_1", "DB1.226,b,16", "DB2.226,b,16"), new Dictionary<int, uint> { [1] = 12031, [2] = 22031 }),
}, pollMs: 5, resetGapMs: 0);

static bool ThrowsArg(Action a) { try { a(); return false; } catch (ArgumentException) { return true; } }

/// <summary>假 PLC：按标签读写 DB1 / DB2，记录每次写请求写了哪些字节；只接受单字节节点 DB1.{地址},b,1</summary>
sealed class FakePlc(int baseAddr) : IOpcTagIo
{
    public byte[] Db1 = new byte[16];
    public byte[] Db2 = new byte[16];
    public List<List<(int Offset, byte Value)>> Requests = [];
    public List<string> Reads = [];
    public Action<byte> OnHead;
    public Action<int, byte> OnWrite;   // 每写一个字节回调一次（模拟 PLC）
    public volatile bool FailWrites, FailReads;
    public Func<int, bool> FailOffset = _ => false;   // 写到这个字节时出错
    public void Clear() => Requests.Clear();
    public string Flat() => string.Join("|", Requests.SelectMany(r => r).Select(t => $"{t.Offset}={t.Value}"));
    public void SetDb2(byte state, int taskNo, int layer, byte sensor) =>
        Db2 = [1, state, (byte)(taskNo >> 8), (byte)taskNo, (byte)(layer >> 24), (byte)(layer >> 16), (byte)(layer >> 8), (byte)layer, sensor, 0, 0, 0, 0, 0, 0, 0];

    public Task WriteTagsAsync(string server, IReadOnlyList<KeyValuePair<string, byte[]>> tags, CancellationToken ct = default)
    {
        if (FailWrites) throw new InvalidOperationException("写失败");
        var req = new List<(int, byte)>();
        foreach (var t in tags)
        {
            var m = System.Text.RegularExpressions.Regex.Match(t.Key, @"^DB1\.(\d+),b,1$");
            if (!m.Success || t.Value.Length != 1) throw new InvalidOperationException("非单字节节点 " + t.Key);
            var off = int.Parse(m.Groups[1].Value) - baseAddr;
            if (FailOffset(off)) throw new InvalidOperationException("写失败");
            Db1[off] = t.Value[0];
            req.Add((off, t.Value[0]));
            OnWrite?.Invoke(off, t.Value[0]);
        }
        Requests.Add(req);
        if (req.Count == 1 && req[0].Item1 == 0) OnHead?.Invoke(req[0].Item2);
        return Task.CompletedTask;
    }

    public Task<byte[]> ReadTagAsync(string server, string tag, CancellationToken ct = default)
    {
        if (FailReads) throw new InvalidOperationException("读失败");
        Reads.Add(tag);
        var m = System.Text.RegularExpressions.Regex.Match(tag, @"^DB1\.(\d+),b,(\d+)$");
        return Task.FromResult(m.Success ? Db1.AsSpan(int.Parse(m.Groups[1].Value) - baseAddr, int.Parse(m.Groups[2].Value)).ToArray() : (byte[])Db2.Clone());
    }
}
