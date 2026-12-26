using System.Reflection;
using System.Text.Json;
using Kean.Domain;
using Kean.Domain.Device.Enums;
using Kean.Domain.Device.Lifts;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Lifts;

sealed class FakeClock : IClock
{
    private long _ticks = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc).Ticks;
    public DateTime UtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
    public void Advance(int ms) => Interlocked.Add(ref _ticks, ms * TimeSpan.TicksPerMillisecond);
}

/// <summary>jobOf：车当前认领的作业；同正式台账，建行时记下作业号</summary>
sealed class TaskStore(Func<int, string?> jobOf) : IDeviceTaskStore
{
    private readonly Dictionary<long, DeviceTask> _rows = [];
    private readonly Dictionary<string, List<long>> _byJob = [];
    public Task SaveAsync(DeviceTask t)
    {
        var job = jobOf(t.RmsId);
        lock (_rows)
        {
            if (!_rows.ContainsKey(t.TaskId) && job != null) { if (!_byJob.TryGetValue(job, out var ids)) _byJob[job] = ids = []; ids.Add(t.TaskId); }
            _rows[t.TaskId] = t;
        }
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<DeviceTask>> LoadByJobAsync(string jobId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_byJob.TryGetValue(jobId, out var ids) ? ids.Select(i => _rows[i]).OrderByDescending(t => t.TaskId).Take(20).ToList() : []); }
    public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.RmsId == rmsId).ToList()); }
    public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.IsActive).ToList()); }
    public Task ClearAsync() { lock (_rows) _rows.Clear(); return Task.CompletedTask; }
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

    public PlcSim(Func<bool> occupied) { _occupied = occupied; Publish(); }
    public bool CanEnter(int layer) { lock (_lock) return _layer == layer && _enter; }
    public bool CanLeave(int layer) { lock (_lock) return _layer == layer && _exit; }
    public string Text { get { lock (_lock) return $"在第{_layer}层 状态{_state} 命令{_cmd} 任务号{_no} 目标层{_target} 允许进{_enter} 允许出{_exit}"; } }

    public void Step()
    {
        lock (_lock)
            if (_state == 1)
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
            _db2 = [1, _state, (byte)(_no >> 8), (byte)_no, 0, 0, 0, (byte)_layer, (byte)((inside ? 1 : 0) | (_state != 1 ? 2 : 0) | (_enter ? 4 : 0) | (_exit ? 8 : 0)), 0, 0, 0, 0, 0, 0, 0];
    }

    public Task<byte[]> ReadTagAsync(string server, string tag, CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(tag.StartsWith("DB1.") ? _db1.AsSpan(int.Parse(tag.Split('.', ',')[1]) - 1000, 2).ToArray() : (byte[])_db2.Clone());
    }
}

/// <summary>假站台：出口放下货以后，隔一段时间才被取走；没取走又放、或两台驮货车同时在一个口里，都记为危险动作</summary>
sealed class Stations(SiteMap map, CellCodeIndex codes, IClock clock, double seconds, Random rnd) : IStationCheckPort
{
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
        foreach (var g in cars.Where(c => c.Loaded && map.Cells[c.Cell] is { Type: CellType.Road, Y: <= 2 }).GroupBy(c => (map.LayerOf(c.Cell), map.Cells[c.Cell].X)))
            if (g.Count() > 1) bad($"第 {g.Key.Item1} 层 X{g.Key.X + 1} 口里同时有车 {string.Join("、", g.Select(c => c.Id))}");
    }

    public Task<IReadOnlyDictionary<StationCheckRequest, StationResult>> CheckAsync(IReadOnlyList<StationCheckRequest> items)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyDictionary<StationCheckRequest, StationResult>>(items.ToDictionary(x => x, x => new StationResult(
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
    public Task UpdateProgressAsync(long no, int status, int rms) => Do(() => { if (_rows.TryGetValue(no, out var r)) _rows[no] = r with { Status = status, RmsId = rms }; });
    public Task StartedAsync(BusinessTask t) => Task.CompletedTask;
    public Task PickedUpAsync(BusinessTask t) => Task.CompletedTask;
    public Task DroppedAsync(BusinessTask t) => Task.CompletedTask;
    public Task FailedAsync(BusinessTask t, string reason) => Task.CompletedTask;
    public Task SetCellLoadedAsync(string code, bool loaded) => Task.CompletedTask;
    public Task FinishAsync(BusinessTask t, int rms) => Do(() => { if (_rows.Remove(t.TaskNo)) Done.Add((t, rms)); });
    public Task CancelledAsync(BusinessTask t, string? by = null) => Do(() => _rows.Remove(t.TaskNo));
}

/// <summary>内存里的 T_DEVICE_TASK，只实现换层台账用到的方法</summary>
sealed class RepoFake : IBackgroundWorkUnit<IInstructionRepository>
{
    private int _id;
    private readonly List<Instruction> _rows = [];
    public int Groups { get { lock (_rows) return _rows.Select(r => r.Task).Distinct().Count(); } }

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
                        if (Owner._rows.FirstOrDefault(r => r.Id == (int)a![0]!) is { } row) row.State = (InstructionState)a![1]!;
                        return Task.CompletedTask;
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

/// <summary>按概率出错的内核存储、指令台账：一半写之前错（没写成），一半写完才报错（其实写成了）</summary>
public class FlakyPort<T> : System.Reflection.DispatchProxy where T : class
{
    private T _inner = null!; private double _rate; private Random _rnd = null!;
    public static T Of(T inner, double rate, int seed)
    {
        if (rate <= 0) return inner;
        var p = Create<T, FlakyPort<T>>();
        var f = (FlakyPort<T>)(object)p;
        (f._inner, f._rate, f._rnd) = (inner, rate, new Random(seed));
        return p;
    }
    protected override object? Invoke(System.Reflection.MethodInfo? m, object?[]? args)
    {
        double dice; lock (_rnd) dice = _rnd.NextDouble();
        if (!FlakyPort.On || dice >= _rate || !m!.Name.StartsWith("Save") && !m.Name.StartsWith("Commit") && !m.Name.StartsWith("Next")) return m!.Invoke(_inner, args);
        if (dice < _rate / 2) m.Invoke(_inner, args);
        var ex = new TimeoutException("测试：写库失败");
        return m.ReturnType == typeof(Task) ? Task.FromException(ex) : typeof(Task).GetMethods().Single(x => x is { Name: nameof(Task.FromException), IsGenericMethod: true }).MakeGenericMethod(m.ReturnType.GetGenericArguments()[0]).Invoke(null, [ex]);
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
