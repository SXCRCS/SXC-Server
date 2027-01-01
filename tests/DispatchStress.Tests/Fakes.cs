using System.Reflection;
using System.Text.Json;
using Kean.Domain;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Lifts;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Lifts;

sealed class FakeClock : IClock
{
    private long _ticks = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc).Ticks;
    public DateTime UtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
    public void Advance(int ms) => Interlocked.Add(ref _ticks, ms * TimeSpan.TicksPerMillisecond);
}

/// <summary>jobOf：车当前认领的作业；同正式台账，建行时记下作业号，同一条路线的序号不能重复（库里的唯一索引）</summary>
sealed class TaskStore(Func<int, string?> jobOf) : IDeviceTaskStore
{
    private readonly Dictionary<long, DeviceTask> _rows = [];
    private readonly Dictionary<string, List<long>> _byJob = [];
    private readonly Dictionary<(string, int), long> _bySeq = [];
    public Task SaveAsync(DeviceTask t)
    {
        var job = jobOf(t.RmsId);
        lock (_rows)
        {
            if (_bySeq.TryGetValue((t.RouteId, t.Seq), out long same) && same != t.TaskId) return Task.FromException(new InvalidOperationException($"路线 {t.RouteId} 的序号 {t.Seq} 已经有了，写不进库"));
            _bySeq[(t.RouteId, t.Seq)] = t.TaskId;
            if (!_rows.ContainsKey(t.TaskId) && job != null) { if (!_byJob.TryGetValue(job, out var ids)) _byJob[job] = ids = []; ids.Add(t.TaskId); }
            _rows[t.TaskId] = t;
        }
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_byJob.TryGetValue(jobId, out var ids) ? ids.Select(i => _rows[i]).OrderByDescending(t => t.TaskId).Take(20).ToList() : []); }
    public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.IsActive).ToList()); }
}

sealed class Codec : IVehicleCodec
{
    public string Protocol => "stress";
    public VehicleStatus? Decode(byte[] frame) => null;
    public Task<EncodedCommand> EncodeAsync(int rmsId, VehicleCommand c) => Task.FromResult(new EncodedCommand(JsonSerializer.SerializeToUtf8Bytes(c), []));
    public int NextTaskNo(int previous) => previous % 255 + 1;
}

/// <summary>假车队：按固定节奏走格、顶升、充放电；撞车、载货穿过有货的货位、提升机没到位就进出，都记为危险动作。</summary>
sealed class Fleet(SiteMap map) : IVehicleLink
{
    public sealed class Car
    {
        public int Id, Cell, Seq, TaskNo, Wait, SeenAt = -1;
        public bool Blind;
        public int? Wrong;            // 这一格读成了哪一格
        public VehicleTaskResult Result = VehicleTaskResult.Success;
        public VehicleCommand? Cmd;
        public TravelAxis Axis;
        public bool Raised, Loaded, Faulty, Lost;   // Lost = 断线：不上报，也收不到指令，手上的指令照常走完
        public double Battery = 90;
        public long LiftRides;
    }

    private readonly object _lock = new();
    public readonly Dictionary<int, Car> Cars = [];
    public readonly HashSet<int> Goods = [];      // 有货的货位
    public readonly HashSet<int> Chargers = [];
    public double Loss;                           // 每帧丢失、重复的概率
    public Random Dice = new(1);
    public Func<int, PlcSim?> LiftAt = _ => null;
    public readonly List<string> Violations = [];
    public Action<int, string> Trace = (_, _) => { };      // 车号、做了什么
    public Action<int, string> OnBad = (_, _) => { };      // 第一时间抓现场
    public Action<int, int>? OnStationDrop;                // 车号、放货的站台格
    public event Action<int, byte[]>? FrameReceived { add { } remove { } }
    public event Action<int>? Disconnected { add { } remove { } }

    public Task SendAsync(int rms, byte[] frame, CancellationToken ct = default)
    {
        var c = JsonSerializer.Deserialize<VehicleCommand>(frame)!;
        lock (_lock)
        {
            var car = Cars[rms];
            if (car.Lost || Loss > 0 && Dice.NextDouble() < Loss) return Task.CompletedTask;
            Trace(rms, $"收到 {c.Kind} #{c.TaskNo} {c.FromCell}→{c.ToCell}（在 {car.Cell}）");
            if (c.TaskNo == car.TaskNo) return Task.CompletedTask;   // 重发
            if (car.Cmd is not null) Bad($"车{rms} 上一条指令没做完就收到新指令 {c.Kind}");
            car.Cmd = c; car.TaskNo = c.TaskNo; car.Result = VehicleTaskResult.Received;
            // 单位 0.5 秒：转向 4 秒、起步 1 秒、设坐标 0.5 秒、顶升 / 放下 4 秒
            car.Wait = c.Kind switch { VehicleCommandKind.Move => c.Axis != car.Axis ? 8 : 2, VehicleCommandKind.SetPosition => 1, _ => 8 };
        }
        return Task.CompletedTask;
    }

    public void Bad(string s, int rms = 0) { if (Violations.Count < 50) Violations.Add(s); OnBad(rms, s); }

    /// <summary>走 0.5 秒：空车每格 1.5 秒，载货每格 2 秒</summary>
    public void Step()
    {
        lock (_lock)
        {
            foreach (var car in Cars.Values)
            {
                if (car.Cmd is not { } c)
                {
                    car.Battery = Chargers.Contains(car.Cell) ? Math.Min(100, car.Battery + 0.04) : Math.Max(1, car.Battery - 0.0005);
                    continue;
                }
                if (car.Faulty) continue;
                car.Battery = Math.Max(1, car.Battery - 0.004);
                if (car.Wait-- > 0) continue;
                bool storage = map.Cells[car.Cell].Type == CellType.Cell;
                switch (c.Kind)
                {
                    case VehicleCommandKind.Move:
                        car.Axis = c.Axis;
                        if (car.Cell != c.ToCell) Advance(car, c);
                        if (car.Cell != c.ToCell) { car.Wait = car.Loaded ? 3 : 2; continue; }
                        break;
                    case VehicleCommandKind.PickUp:
                        car.Raised = true;
                        car.Loaded = !storage || Goods.Remove(car.Cell);   // 层间线上总有货等着
                        if (!car.Loaded) Bad($"车{car.Id} 在空货位 {car.Cell} 取货");
                        break;
                    case VehicleCommandKind.DropOff:
                        if (car.Loaded && storage && !Goods.Add(car.Cell)) Bad($"车{car.Id} 放到已有货的格 {car.Cell}");
                        if (car.Loaded && !storage) OnStationDrop?.Invoke(car.Id, car.Cell);
                        car.Raised = car.Loaded = false;
                        break;
                    case VehicleCommandKind.SetPosition:
                        if (LiftAt(car.Cell) is not { } p || !p.CanLeave(map.LayerOf(c.ToCell))) Bad($"车{car.Id} 提升机没到第 {map.LayerOf(c.ToCell)} 层就改坐标", car.Id);
                        car.Cell = c.ToCell; car.LiftRides++;
                        break;
                }
                car.Cmd = null; car.Result = VehicleTaskResult.Success;
                Trace(car.Id, $"做完 {c.Kind} #{c.TaskNo}，在 {car.Cell}");
            }
            foreach (var g in Cars.Values.GroupBy(c => c.Cell).Where(g => g.Count() > 1))
                Bad($"撞车：格 {g.Key} 同时有车 {string.Join("、", g.Select(c => c.Id))}");
        }
    }

    private void Advance(Car car, VehicleCommand c)
    {
        var (a, b) = (map.Cells[car.Cell], map.Cells[c.ToCell]);
        if (map.LayerOf(car.Cell) != map.LayerOf(c.ToCell) || (a.X != b.X && a.Y != b.Y))
        {
            Bad($"车{car.Id} 不是同层直线 {car.Cell}→{c.ToCell}");
            car.Cell = c.ToCell;
            return;
        }
        int next = car.Cell + Math.Sign(b.X - a.X) + Math.Sign(b.Y - a.Y) * map.Width;
        if (LiftAt(next) is { } pin && !pin.CanEnter(map.LayerOf(next))) Bad($"车{car.Id} 提升机没在第 {map.LayerOf(next)} 层等就进轿厢", car.Id);
        if (LiftAt(car.Cell) is { } pout && !pout.CanLeave(map.LayerOf(car.Cell))) Bad($"车{car.Id} 提升机没允许就出轿厢", car.Id);
        if (car.Loaded && Goods.Contains(next)) Bad($"车{car.Id} 载货穿过有货的格 {next}");
        if (map.Cells[next].Type == CellType.Wall) Bad($"车{car.Id} 开进禁用格 {next}");
        car.Cell = next;
    }

    public double Blank, Misread;                 // 行驶中每到一格，这一格漏扫、读成同层别的格的概率
    public int Blanks, Misreads;
    /// <summary>车这一帧读到的格码。一格要么一直扫不到，要么一直读错，离开才好；停着的不受影响</summary>
    private int? Scan(Car c)
    {
        if (Blank + Misread <= 0 || c.Cmd is not { Kind: VehicleCommandKind.Move }) { c.SeenAt = c.Cell; c.Blind = false; c.Wrong = null; return c.Cell; }
        if (c.SeenAt != c.Cell)
        {
            c.SeenAt = c.Cell;
            c.Wrong = null;
            double d = Dice.NextDouble();
            if (c.Blind = d < Blank) Blanks++;
            else if (d < Blank + Misread)
            {
                Misreads++;
                int layer = c.Cell - map.LocalOf(c.Cell), wrong;
                do wrong = layer + Dice.Next(map.LayerSize); while (map.Cells[wrong].Type == CellType.Wall || wrong == c.Cell);
                c.Wrong = wrong;
            }
        }
        return c.Blind ? null : c.Wrong ?? c.Cell;
    }

    public List<(int Id, VehicleStatus Status)> Statuses()
    {
        lock (_lock)
            return Cars.Values.Where(c => !c.Lost).SelectMany(c => Enumerable.Repeat(c, Loss <= 0 ? 1 : Dice.NextDouble() is var d && d < Loss ? 0 : d < Loss * 2 ? 2 : 1)).Select(c => (c.Id, new VehicleStatus(++c.Seq, c.TaskNo, c.Result, Scan(c), c.Cell,
                c.Faulty ? VehicleRunState.Fault : c.Cmd is null ? VehicleRunState.Ready : VehicleRunState.Busy,
                c.Cmd is { Kind: VehicleCommandKind.Move } && !c.Faulty, c.Loaded ? LoadState.Loaded : LoadState.Empty, c.Raised, false,
                Math.Round(c.Battery), c.Faulty ? [7] : [], 0, 1))).ToList();
    }

    public bool AnyIn(Func<int, bool> cell) { lock (_lock) return Cars.Values.Any(c => cell(c.Cell)); }
}

/// <summary>假提升机 PLC：取车 / 送车用时 10 秒 + 每层 5 秒。标签基址 1000</summary>
sealed class PlcSim : IOpcTagIo
{
    private readonly object _lock = new();
    private readonly byte[] _db1 = new byte[16];
    private byte[] _db2 = new byte[16];
    private readonly Func<bool> _occupied;
    private byte _state;
    private int _no, _layer = 1, _target, _cmd, _left;
    private bool _enter, _exit;
    public long BusySteps;
    public Action<string> Trace = _ => { };
    /// <summary>坏了：报故障、不动，命令收不下</summary>
    public volatile bool Broken;

    public PlcSim(Func<bool> occupied) { _occupied = occupied; Publish(); }
    public bool CanEnter(int layer) { lock (_lock) return _layer == layer && _enter; }
    public bool CanLeave(int layer) { lock (_lock) return _layer == layer && _exit; }
    public string Text { get { lock (_lock) return $"在第{_layer}层 状态{_state} 命令{_cmd} 任务号{_no} 目标层{_target} 允许进{_enter} 允许出{_exit}"; } }

    public void Step()
    {
        lock (_lock)
            if (_state == 1 && !Broken)
            {
                BusySteps++;
                if (--_left <= 0) { _layer = _target; _state = 2; _enter = _cmd == 2; _exit = _cmd == 3; Trace($"PLC 到第 {_layer} 层，任务 {_no} 完成，允许{(_enter ? "进" : "出")}"); }
            }
        Publish();
    }

    public Task WriteTagsAsync(string server, IReadOnlyList<KeyValuePair<string, byte[]>> tags, CancellationToken ct = default)
    {
        lock (_lock)
            foreach (var t in tags)
            {
                int off = int.Parse(t.Key.Split('.', ',')[1]) - 1000;
                byte v = t.Value[0];
                _db1[off] = v;
                if (off is 0 or 8 or 9) Trace($"PLC 写 字节{off}={v}{(off == 0 && v == 1 ? $"：{(_db1[1] == 2 ? "取车" : "送车")} 任务 {(_db1[2] << 8) | _db1[3]} 去第 {((_db1[4] << 24) | (_db1[5] << 16) | (_db1[6] << 8) | _db1[7]) / 10000} 层" : "")}（原状态{_state} 在第{_layer}层）");
                if (off == 9 && v == 6) { _enter = _exit = false; _db1[8] = _db1[9] = 0; }
                else if (off == 0 && v == 2 && _state == 2) _state = 0;
                else if (off == 0 && v == 1)
                {
                    _cmd = _db1[1]; _no = (_db1[2] << 8) | _db1[3];
                    _target = ((_db1[4] << 24) | (_db1[5] << 16) | (_db1[6] << 8) | _db1[7]) / 10000;
                    _state = 1; _enter = _exit = false; _left = 20 + 10 * Math.Abs(_layer - _target);
                }
            }
        Publish();
        return Task.CompletedTask;
    }

    private void Publish()
    {
        bool inside = _occupied();
        lock (_lock)
            _db2 = [1, Broken ? (byte)150 : _state, (byte)(_no >> 8), (byte)_no, 0, 0, 0, (byte)_layer, (byte)((inside ? 1 : 0) | (_state != 1 ? 2 : 0) | (_enter ? 4 : 0) | (_exit ? 8 : 0)), 0, 0, 0, 0, 0, 0, 0];
    }

    public Task<byte[]> ReadTagAsync(string server, string tag, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(tag.StartsWith("DB1.") ? _db1.AsSpan(int.Parse(tag.Split('.', ',')[1]) - 1000, 2).ToArray() : (byte[])_db2.Clone());
    }
}

/// <summary>假站台：出口放下货以后，隔一段时间才被取走；没取走又放、或两台驮货车同时在一个口里，都记为危险动作</summary>
sealed class Stations(SiteMap map, CellCodeIndex codes, IClock clock, double seconds, Random rnd, double flip = 0) : IStationCheckPort
{
    /// <summary>flip：每 30 秒一段，站台有这么大概率在这一段里不能取、不能放（现场有人放了货、设备切了模式）</summary>
    private bool Down(int cell, DateTime at) => flip > 0 && new Random((int)((cell * 7919L + at.Ticks / (30 * TimeSpan.TicksPerSecond) * 104729L) % int.MaxValue)).NextDouble() < flip;
    private readonly Dictionary<int, int> _row = [];          // 车 → 上次在第几排
    public int Entered;                                       // 驮着货从外面开进口的次数
    public readonly List<int> EnteredDown = [];               // 其中站台不能放还开进去的：那时已经坏了几秒
    private readonly object _lock = new();
    private readonly Dictionary<int, DateTime> _until = [];   // 出口（放货格）→ 货被取走的时间
    public readonly List<double> Gaps = [];                   // 货取走到下一托放下，隔了多少秒
    public int Drops;

    public void Dropped(int rms, int cell, Action<string> bad)
    {
        lock (_lock)
        {
            if (_until.TryGetValue(cell, out var until))
            {
                if (until > clock.UtcNow) bad($"车{rms} 放到还有货的站台 {codes.CodeOf(cell)}");
                Gaps.Add((clock.UtcNow - until).TotalSeconds);
            }
            Drops++;
            _until[cell] = clock.UtcNow.AddSeconds(seconds * (0.5 + rnd.NextDouble()));
        }
    }

    public void Watch(IEnumerable<Fleet.Car> cars, Action<string> bad)
    {
        foreach (var c in cars)
        {
            int y = map.Cells[c.Cell].Y, x = map.Cells[c.Cell].X;
            if (c.Loaded && y <= 2 && _row.GetValueOrDefault(c.Id) > 2 && map.Cells[c.Cell].Type == CellType.Road)
            {
                Entered++;
                int station = map.GlobalOf(map.LayerOf(c.Cell), map.Width + x);
                int down = 0;
                while (down < 60 && Down(station, clock.UtcNow.AddSeconds(-down))) down++;
                if (down > 0) EnteredDown.Add(down);
            }
            _row[c.Id] = y;
        }
        foreach (var g in cars.Where(c => c.Loaded && map.Cells[c.Cell] is { Type: CellType.Road, Y: <= 2 }).GroupBy(c => (map.LayerOf(c.Cell), map.Cells[c.Cell].X)))
            if (g.Count() > 1) bad($"第 {g.Key.Item1} 层 X{g.Key.X + 1} 口里同时有车 {string.Join("、", g.Select(c => c.Id))}");
    }

    public Task<IReadOnlyDictionary<StationCheckRequest, StationResult>> CheckAsync(IReadOnlyList<StationCheckRequest> items)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyDictionary<StationCheckRequest, StationResult>>(items.ToDictionary(x => x, x => new StationResult(
                codes.TryGetCell(x.CellCode, out int at) && Down(at, clock.UtcNow) ? x.Drop ? StationState.Goods : StationState.Empty :
                x.Drop && codes.TryGetCell(x.CellCode, out int c) && _until.TryGetValue(c, out var until) && until > clock.UtcNow ? StationState.Goods : StationState.Ready)));
    }
}

/// <summary>假业务表 rms_tasks</summary>
sealed class TaskTable : IBusinessTaskPort
{
    private readonly object _lock = new();
    private readonly Dictionary<long, BusinessTask> _rows = [];
    public readonly List<(BusinessTask Task, int Rms)> Done = [];
    private Task Do(Action a) { lock (_lock) a(); return Task.CompletedTask; }

    public void Add(BusinessTask t) { lock (_lock) _rows[t.TaskNo] = t; }
    public List<BusinessTask> All() { lock (_lock) return _rows.Values.ToList(); }
    public int Count { get { lock (_lock) return _rows.Count; } }

    public Task<IReadOnlyList<BusinessTask>> ScanAsync() => Task.FromResult<IReadOnlyList<BusinessTask>>(All());
    public Task<bool> BindJobAsync(long no, string jobId)
    {
        lock (_lock)
        {
            if (!_rows.TryGetValue(no, out var r)) return Task.FromResult(false);
            _rows[no] = r with { JobId = jobId };
            return Task.FromResult(true);
        }
    }
    public Task<bool> UpdateProgressAsync(long no, int status, int rms, string? remark = null)
    {
        lock (_lock)
        {
            // 同真库：行没了，或已取消、改车的不改；改车处理完可以清回 0
            if (!_rows.TryGetValue(no, out var r) || r.Status >= 600 && !(status == 0 && r.Status == 600)) return Task.FromResult(false);
            _rows[no] = r with { Status = status, RmsId = rms };
            return Task.FromResult(true);
        }
    }
    public Task StartedAsync(BusinessTask t) => Task.CompletedTask;
    public Task PickedUpAsync(BusinessTask t) => Task.CompletedTask;
    public Task DroppedAsync(BusinessTask t) => Task.CompletedTask;
    public Task FailedAsync(BusinessTask t, string reason) => Task.CompletedTask;
    public Task SetCellLoadedAsync(string code, bool loaded) => Task.CompletedTask;
    /// <summary>备注写了几次，按提示代码分</summary>
    public readonly Dictionary<string, int> Remarks = [];
    public Task UpdateRemarksAsync(IReadOnlyList<(long TaskNo, string Remark)> items) => Do(() =>
    {
        foreach (var (no, remark) in items)
        {
            string code = remark.StartsWith('{') ? JsonDocument.Parse(remark).RootElement.GetProperty("code").GetString()! : "清掉";
            Remarks[code] = Remarks.GetValueOrDefault(code) + 1;
            if (_rows.TryGetValue(no, out var r)) _rows[no] = r with { Remark = remark };
        }
    });
    public Task FinishAsync(BusinessTask t, int rms) => Do(() => { if (_rows.Remove(t.TaskNo)) Done.Add((t, rms)); });
    public Task CancelledAsync(BusinessTask t) => Do(() => _rows.Remove(t.TaskNo));
}

/// <summary>内存里的 T_DEVICE_TASK，只实现换层台账用到的方法</summary>
sealed class RepoFake : IBackgroundWorkUnit<IInstructionRepository>
{
    private int _id;
    private readonly List<Instruction> _rows = [];
    public int Groups { get { lock (_rows) return _rows.Select(r => r.Task).Distinct().Count(); } }
    /// <summary>人在任务中心删这台提升机的换层组</summary>
    public void DeleteLift(string device) { lock (_rows) _rows.RemoveAll(r => r.OriginalDevice == device); }

    private IInstructionRepository Open()
    {
        var p = DispatchProxy.Create<IInstructionRepository, Proxy>();
        ((Proxy)(object)p).Owner = this;
        return p;
    }

    public Task<T> Execute<T>(Func<IInstructionRepository, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default) => work(Open());
    public Task Execute(Func<IInstructionRepository, Task> work, bool replayable = false, CancellationToken cancellationToken = default) => work(Open());
    public T ExecuteSync<T>(Func<IInstructionRepository, Task<T>> work, bool replayable = false) => work(Open()).GetAwaiter().GetResult();
    public void ExecuteSync(Func<IInstructionRepository, Task> work, bool replayable = false) => work(Open()).GetAwaiter().GetResult();

    public class Proxy : DispatchProxy
    {
        internal RepoFake Owner = null!;
        protected override object? Invoke(MethodInfo? m, object?[]? a)
        {
            lock (Owner._rows)
                switch (m!.Name)
                {
                    case nameof(IInstructionRepository.GetInstructions):
                        IEnumerable<Instruction> hit = Owner._rows;
                        foreach (var (p, v) in ((string property, object value)[])a![0]!) hit = hit.Where(r => Equals(typeof(Instruction).GetProperty(p)!.GetValue(r), v));
                        return Task.FromResult<IEnumerable<Instruction>>(hit.ToList());
                    case nameof(IInstructionRepository.CreateInstruction):
                        var i = (Instruction)a![0]!;
                        i.Id = ++Owner._id;
                        Owner._rows.Add(i);
                        return Task.FromResult(i.Id);
                    case nameof(IInstructionRepository.UpdateState):
                        if (Owner._rows.FirstOrDefault(r => r.Id == (int)a![0]!) is not { } row || !((InstructionState[])a![2]!).Contains(row.State)) return Task.FromResult(false);
                        row.State = (InstructionState)a[1]!;
                        return Task.FromResult(true);
                    case nameof(IInstructionRepository.DeleteInstruction):
                        Owner._rows.RemoveAll(r => ((int[])a![0]!).Contains(r.Id));
                        return Task.CompletedTask;
                    default:
                        throw new NotSupportedException(m.Name);
                }
        }
    }
}

/// <summary>登记完车以后才开始出错</summary>
public static class FlakyPort { public static volatile bool On; }

/// <summary>数据库卡住：这次写要过几秒到十几秒（假时钟）才有结果，一半最后写成，一半报超时、没写进去</summary>
public static class StuckDb
{
    private static readonly List<(DateTime Until, TaskCompletionSource<bool> Tcs)> Waits = [];
    private static readonly Random Rnd = new(7);
    public static Func<DateTime> Now = () => DateTime.UtcNow;
    public static int Count;

    /// <summary>这次卡不卡：空 = 不卡；结果 = 最后写成没有</summary>
    public static Task<bool>? Hit(double rate, double seconds = 15)
    {
        lock (Waits)
        {
            if (!FlakyPort.On || rate <= 0 || Rnd.NextDouble() >= rate) return null;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Waits.Add((Now().AddSeconds(1 + Rnd.NextDouble() * (seconds - 1)), tcs));
            Count++;
            return tcs.Task;
        }
    }

    /// <summary>每步调一次：到时候的放开</summary>
    public static void Step()
    {
        lock (Waits)
        {
            foreach (var w in Waits.Where(w => w.Until <= Now())) w.Tcs.SetResult(Rnd.Next(2) == 0);
            Waits.RemoveAll(w => w.Until <= Now());
        }
    }

    public static async Task<T> LateAsync<T>(Task<bool> stuck, Func<Task<T>> write) => await stuck ? await write() : throw new TimeoutException("测试：写库卡住，超时");
}

/// <summary>按概率出错、卡住的内核存储、指令台账：出错的一半写之前错（没写成），一半写完才报错（其实写成了）</summary>
public class FlakyPort<T> : System.Reflection.DispatchProxy where T : class
{
    private T _inner = null!; private double _rate, _hang; private Random _rnd = null!;
    public static T Of(T inner, double rate, double hang, int seed)
    {
        if (rate <= 0 && hang <= 0) return inner;
        var p = Create<T, FlakyPort<T>>();
        var f = (FlakyPort<T>)(object)p;
        (f._inner, f._rate, f._hang, f._rnd) = (inner, rate, hang, new Random(seed));
        return p;
    }
    private object? Call(System.Reflection.MethodInfo m, object?[]? args) { lock (_inner) return m.Invoke(_inner, args); }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
    {
        double dice; lock (_rnd) dice = _rnd.NextDouble();
        bool save = m!.Name.StartsWith("Save");
        if (save && StuckDb.Hit(_hang) is { } stuck) return StuckDb.LateAsync(stuck, async () => { await (Task)Call(m, args)!; return true; });
        if (!FlakyPort.On || dice >= _rate || !save && !m.Name.StartsWith("Take")) return Call(m, args);
        if (dice < _rate / 2) Call(m, args);
        var ex = new TimeoutException("测试：写库失败");
        return m.ReturnType == typeof(Task) ? Task.FromException(ex) : typeof(Task).GetMethods().Single(x => x is { Name: nameof(Task.FromException), IsGenericMethod: true }).MakeGenericMethod(m.ReturnType.GetGenericArguments()[0]).Invoke(null, [ex]);
    }
}

/// <summary>业务表：写一张单会卡住（同一行被锁）；读整表有时也会卡</summary>
public class StuckTable : System.Reflection.DispatchProxy
{
    private IBusinessTaskPort _inner = null!; private double _hang;
    public static IBusinessTaskPort Of(IBusinessTaskPort inner, double hang)
    {
        if (hang <= 0) return inner;
        var p = Create<IBusinessTaskPort, StuckTable>();
        (((StuckTable)(object)p)._inner, ((StuckTable)(object)p)._hang) = (inner, hang);
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
    {
        if (StuckDb.Hit(_hang, 5) is not { } stuck) return m!.Invoke(_inner, args);
        if (m!.ReturnType == typeof(Task)) return StuckDb.LateAsync(stuck, async () => { await (Task)m.Invoke(_inner, args)!; return true; });
        if (m.ReturnType == typeof(Task<bool>)) return StuckDb.LateAsync(stuck, () => (Task<bool>)m.Invoke(_inner, args)!);
        if (m.ReturnType == typeof(Task<IReadOnlyList<BusinessTask>>)) return StuckDb.LateAsync(stuck, () => (Task<IReadOnlyList<BusinessTask>>)m.Invoke(_inner, args)!);
        return m.Invoke(_inner, args);
    }
}

/// <summary>内存里的作业表，写会卡住：配正式的 PersistentJobStore 用</summary>
sealed class JobTable(double hang) : IBackgroundWorkUnit<IKernelJobRepository>
{
    private readonly Dictionary<string, KernelJobModel> _rows = [];
    public class Repo : System.Reflection.DispatchProxy
    {
        internal Dictionary<string, KernelJobModel> Rows = null!;
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a)
        {
            lock (Rows)
                switch (m!.Name)
                {
                    case nameof(IKernelJobRepository.GetActiveJobsAsync): return Task.FromResult(new List<KernelJobModel>());
                    case nameof(IKernelJobRepository.GetMaxOutboxSeqAsync) or nameof(IKernelJobRepository.GetArchivedClaimVersionAsync): return Task.FromResult(0L);
                    case nameof(IKernelJobRepository.GetJobForUpdateAsync): return Task.FromResult(Rows.GetValueOrDefault((string)a![1]!));
                    case nameof(IKernelJobRepository.InsertJobAsync) or nameof(IKernelJobRepository.OverwriteFinishedJobAsync): Rows[((KernelJobModel)a![0]!).job_id] = (KernelJobModel)a[0]!; return Task.CompletedTask;
                    case nameof(IKernelJobRepository.TryUpdateJobVersionAsync):
                        var row = (KernelJobModel)a![0]!;
                        if (Rows[row.job_id].job_version != (long)a[1]!) return Task.FromResult(false);
                        Rows[row.job_id] = row;
                        return Task.FromResult(true);
                    default: return m.ReturnType == typeof(void) ? null : Task.CompletedTask;
                }
        }
    }
    private IKernelJobRepository Open() { var p = System.Reflection.DispatchProxy.Create<IKernelJobRepository, Repo>(); ((Repo)(object)p).Rows = _rows; return p; }
    public Task<T> Execute<T>(Func<IKernelJobRepository, Task<T>> work, bool replayable = false, CancellationToken cancellationToken = default) =>
        StuckDb.Hit(hang, 5) is { } stuck ? StuckDb.LateAsync(stuck, () => work(Open())) : work(Open());
    public Task Execute(Func<IKernelJobRepository, Task> work, bool replayable = false, CancellationToken cancellationToken = default) => Execute(async r => { await work(r); return true; }, replayable, cancellationToken);
    public T ExecuteSync<T>(Func<IKernelJobRepository, Task<T>> work, bool replayable = false) => throw new NotSupportedException();
    public void ExecuteSync(Func<IKernelJobRepository, Task> work, bool replayable = false) => throw new NotSupportedException();
}

/// <summary>核对“没写进库的不发给车”：放行、路线、取消发出去的那一刻，库里都已经有了</summary>
sealed class Outgoing(InMemoryKernelStore db, Action<string> bad)
{
    public int Permits, Routes;
    private VehicleSnapshot? Row(int rms) { lock (db) return db.Vehicles.GetValueOrDefault(rms); }
    public void Permit(int rms, string routeId, int to)
    {
        Interlocked.Increment(ref Permits);
        if (Row(rms) is { } s && s.Route?.RouteId == routeId && !(s.Granted is { } g && g.Step >= to)) bad($"放行没写进库就发给车{rms}：{routeId} 第 {to} 步，库里 {s.Granted?.Step}");
    }
    public void Command(System.Reflection.MethodInfo m, object?[] a)
    {
        if (m.Name == nameof(IVehicleCommandPort.DispatchRouteAsync) && a[1] is Kean.Domain.Kernel.Models.Route r)
        {
            Interlocked.Increment(ref Routes);
            if (Row((int)a[0]!)?.Route?.RouteId != r.RouteId) bad($"路线没写进库就发给车{a[0]}：{r.RouteId}");
        }
    }
    public class Commands : System.Reflection.DispatchProxy
    {
        internal IVehicleCommandPort Inner = null!; internal Outgoing Check = null!;
        protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? a) { Check.Command(m!, a!); return m!.Invoke(Inner, a); }
    }
    public IVehicleCommandPort Wrap(IVehicleCommandPort inner) { var p = System.Reflection.DispatchProxy.Create<IVehicleCommandPort, Commands>(); (((Commands)(object)p).Inner, ((Commands)(object)p).Check) = (inner, this); return p; }

    public sealed class Permitting(ISegmentPermitPort inner, Outgoing check) : ISegmentPermitPort
    {
        public event Action<PermitPush>? PermitAvailable { add => inner.PermitAvailable += value; remove => inner.PermitAvailable -= value; }
        public async Task<SegmentPermitResult> RequestPermitAsync(int rmsId, string routeId, int fromStep, int toStep, CancellationToken ct = default)
        {
            var r = await inner.RequestPermitAsync(rmsId, routeId, fromStep, toStep, ct);
            if (r is SegmentPermitResult.Grant g) check.Permit(rmsId, routeId, g.ToStep); else if (r is SegmentPermitResult.Truncated t) check.Permit(rmsId, routeId, t.ToStep);
            return r;
        }
    }
}

/// <summary>按概率写失败的作业库：返回没写成，数据不变</summary>
public class FlakyJobs : System.Reflection.DispatchProxy
{
    private IJobStore _inner = null!; private double _rate; private Random _rnd = null!;
    public static IJobStore Of(IJobStore inner, double rate, int seed)
    {
        var p = Create<IJobStore, FlakyJobs>();
        var f = (FlakyJobs)(object)p;
        (f._inner, f._rate, f._rnd) = (inner, rate, new Random(seed));
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
    {
        bool fail; lock (_rnd) fail = _rnd.NextDouble() < _rate;
        if (fail && m!.Name == nameof(IJobStore.TryClaimAsync)) return Task.FromResult(new ClaimResult(false, "测试：写库失败"));
        if (fail && m!.ReturnType == typeof(Task<bool>)) return Task.FromResult(false);
        if (fail && m!.Name == nameof(IJobStore.AddAsync)) return Task.FromException(new TimeoutException("测试：写库失败"));   // 正式的作业库建作业写不进时抛错
        return m!.Invoke(_inner, args);
    }
}

/// <summary>
/// 量算路：从提交进内核到算完的结果排到、开始处理，用真实时间量（跨不跨拍看的就是这一段）；cross = 人为让这么大比例的算路跨过一拍，
/// 看作废后在内核循环里重算要多久。记录在内核循环线程上调用
/// </summary>
sealed class PlanWatch(FakeClock clock, double cross, int seed) : IKernelInputRecorder
{
    private readonly Random _dice = new(seed + 3000);
    private long _enter, _result;
    private bool _crossed, _planned;
    public readonly List<double> Plan = [], Commit = [], Again = [];   // 算路（含排队）；算完以后到返回：没跨拍的；跨了拍、在循环里重算的
    public int Queued, Refused;
    public void Record(KernelInputRecord x)
    {
        if (x.Name == "SubmitMove") { _enter = System.Diagnostics.Stopwatch.GetTimestamp(); _planned = false; }
        if (x.Kind != KernelMessageKind.PlanCommit) return;
        _result = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (Plan) Plan.Add(System.Diagnostics.Stopwatch.GetElapsedTime(_enter, _result).TotalMilliseconds);
        _planned = true;
        if (_crossed = _dice.NextDouble() < cross) clock.Advance(1000);
    }
    public class Port : DispatchProxy
    {
        internal ISiteRuntime Inner = null!; internal PlanWatch Watch = null!;
        protected override object? Invoke(MethodInfo? m, object?[]? a) => m!.Name == nameof(ISiteRuntime.SubmitMoveAsync) ? Watch.SubmitAsync((Task<MoveResult>)m.Invoke(Inner, a)!) : m.Invoke(Inner, a);
    }
    private async Task<MoveResult> SubmitAsync(Task<MoveResult> work)
    {
        var r = await work;
        if (!_planned) return r;
        lock (Plan) (_crossed ? Again : Commit).Add(System.Diagnostics.Stopwatch.GetElapsedTime(_result).TotalMilliseconds);
        if (_crossed) { if (r.Queued) Queued++; else if (!r.Accepted && r.Outcome != CommitOutcome.InProgress) Refused++; }
        _planned = false;
        return r;
    }
    public ISiteRuntime Wrap(ISiteRuntime inner) { var p = DispatchProxy.Create<ISiteRuntime, Port>(); (((Port)(object)p).Inner, ((Port)(object)p).Watch) = (inner, this); return p; }
    public static string Text(List<double> x) => x.Count == 0 ? "没有" : x.Order().ToList() is var s ? $"{s.Count} 次，平均 {s.Average():F1}、99% 在 {s[(int)(s.Count * 0.99)]:F0} 以内、最长 {s[^1]:F0} 毫秒" : "";
}
