using Kean.Domain.Device.Drivers;
using Kean.Domain.Device.Vehicles.Galaxis;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Dispatch;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using Kean.Infrastructure.Connection.Kernel.Galaxis;
using Types = Kean.Domain.Device.Vehicles.Galaxis.GalaxisCodec.TaskTypes;

/// <summary>取货全流程：真实内核、车辆网关、Galaxis 编解码、派车执行器、业务桥接；车是假的，校验规则同仿真器（下发载荷、托板和实际载货不一致就回 3）。</summary>
static class PickupTests
{
    private const int W = 12, H = 8, Start = 1 * W + 8, End = 3 * W + 8, Empty = 5 * W + 8, Other = 6 * W + 3;

    public static async Task RunAsync(Action<bool, string> check)
    {
        await using (var s = new Site())
        {
            GalaxisCodec.Status Beat(int pallet, int rack) => s.Car.Status() with { PalletStatus = pallet, HasRack = rack };
            check(s.Codec.Normalize(Beat(0, 0)).Load == LoadState.Empty, "心跳：托板在低位、上方有货 = 空车停在货下");
            check(s.Codec.Normalize(Beat(1, 0)).Load == LoadState.Loaded && s.Codec.Normalize(Beat(1, 1)).Load == LoadState.Empty, "心跳：托板在上位才按上方有没有货判载货");
            check(s.Codec.Normalize(Beat(2, 0)).Load is null, "心跳：托板异常时载货说不清");

            await s.StartAsync();
            s.Car.Goods.Add(Start);
            s.Table.Add(1, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(1));
            check(s.Car.Done.IndexOf(Types.Lift) is >= 0 and var up && s.Car.Done.LastIndexOf(Types.Lower) > up && s.Car.Rejected == 0, "起点有货：先顶升再带货走，车没有回 3");
            check(s.Car.Goods.SetEquals([End]) && s.Table.Picked.SequenceEqual([1L]), "起点有货：货送到终点，起点取货回写一次");
        }
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Table.Add(2, Empty, End);
            await s.RunUntilAsync(() => s.Store.Get("RMS-2") is { Status: JobStatus.ManualRequired });
            var j = s.Store.Get("RMS-2")!;
            check(j.ClaimedBy is null && !s.Car.Raised && s.Car.Rejected == 0, "起点没货：空顶后放下托板，车解绑，没有带货行驶");
            check(s.Table.Picked.Count == 0 && s.GoodsChanged.Count == 0, "起点没货：不清起点货位");
            await s.RunUntilAsync(() => s.Table.Failed.TryGetValue(2, out var why) && why.Contains("没有取到货"));
            check(true, "起点没货：原因写给 WMS");
            await s.RunUntilAsync(() => s.Table.Rms(2) == 0);
            check(true, "起点没货：业务行清掉车号，人工可以完成指令组");

            s.Car.Goods.Add(Start);
            s.Table.Add(3, Start, End);
            await s.RunUntilAsync(() => s.Table.Done.Contains(3));
            check(s.Car.Rejected == 0, "起点没货：同一台车接着做下一单");
            s.Table.Set(2, r => r with { Status = 900 });
            await s.RunUntilAsync(() => s.Store.Get("RMS-2")!.Status == JobStatus.Cancelled && !s.Table.Has(2));
            check(true, "起点没货：业务取消后作业作废、业务行删除");
        }
        await using (var s = new Site())
        {
            await s.StartAsync();
            s.Coordinator.DispatchPaused = true;
            s.Table.Add(4, Start, End);
            await s.RunUntilAsync(() => s.Store.Get("RMS-4") is not null && s.Table.Job(4) is not null);
            s.Table.Set(4, r => r with { Level = 7 });
            await s.RunUntilAsync(() => s.Store.Get("RMS-4")!.Priority == 7);
            check(s.Store.Get("RMS-4")!.Status == JobStatus.New, "排队中的作业：业务改优先级后按新的排");
            s.Table.Set(4, r => r with { Status = 900 });
            await s.RunUntilAsync(() => !s.Table.Has(4));
            check(s.Store.Get("RMS-4")!.Status == JobStatus.Cancelled && s.Car.Done.Count == 0, "排队中的作业：取消后不再派车");
            s.Table.Add(5, Start, End, status: 900);
            await s.RunUntilAsync(() => !s.Table.Has(5));
            check(s.Store.Get("RMS-5") is null, "还没入池就取消：不建作业，直接删行");
        }
    }

    private sealed class Site : IAsyncDisposable
    {
        public readonly Table Table; public readonly CarSim Car; public readonly GalaxisVehicleCodec Codec;
        public readonly InMemoryJobStore Store = new("s"); public readonly DispatchCoordinator Coordinator;
        public readonly List<(int, bool)> GoodsChanged = [];
        private readonly Clock _clock = new();
        private readonly TcpVehicleGateway _gateway; private readonly SiteRuntime _rt; private readonly BusinessBridge _bridge;
        private int _now;

        public Site()
        {
            var map = new SiteMap(W, H, Enumerable.Range(0, W * H).Select(i => new CellMeta(i, i % W, i / W, i is Start or End or Empty ? CellType.Cell : CellType.Road)).ToArray(),
                Layers: [1], Config: new KernelConfig(AutoRecoverOnReconnect: true));
            var codes = new CellCodeIndex(Enumerable.Range(0, W * H).Select(i => ($"01-{i % W + 1:D2}-{i / W + 1:D2}", i)));
            Table = new Table(codes);
            var options = new GalaxisOptions { SwapXY = true, DefaultSpacingMm = 1000 };
            var wire = new GalaxisWireMap(map, options);
            var driver = new FourWayVehicleGalaxisDriver(null, null);
            Codec = new GalaxisVehicleCodec(wire, options, _ => driver);
            Car = new CarSim(wire, Other);
            var model = new FourWayModelAdapter("m");
            _gateway = new TcpVehicleGateway(map, model, Codec, Car, new TaskStore(), _clock, new VehicleGatewayOptions { TimerMs = 2, MailboxWarnDepth = 0, AckTimeoutMs = 3000, OfflineMs = 60000 });
            _rt = new SiteRuntime(map, [model], _gateway, _gateway, _clock, new InMemoryKernelStore());
            _gateway.AttachPermitPort(_rt.PermitPort);
            var d = StrategyConfig.Default(map.ConfigVersion);
            var cfg = d with { Charging = d.Charging with { Enabled = false } };
            var telemetry = new TelemetryStore();
            long seq = 0;
            _gateway.Telemetry += e => telemetry.Report(e.RmsId, e.BatteryPercent, _clock.UtcNow, Interlocked.Increment(ref seq));
            var builder = new StrategySnapshotBuilder("s", _rt, map, () => cfg, Store, telemetry, [new VehicleProfile(1)], [], () => _clock.UtcNow, _rt.UtcOfTick(0));
            var moves = new KernelMoveGateway(_rt);
            Coordinator = new DispatchCoordinator("s", cfg, map, new Dictionary<string, IVehicleAdapter> { ["m"] = model }, Store, moves, builder,
                new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => _clock.UtcNow);
            _bridge = new BusinessBridge(map, codes, Table, Store, Coordinator, moves, (r, k) => _gateway.ServiceAsync(r, k), async () => (await _rt.QueryAsync()).Vehicles,
                () => _now, () => _clock.UtcNow, new BridgeOptions(), onGoodsChanged: (c, g) => { GoodsChanged.Add((c, g)); return _rt.SetGoodsStateAsync(c, g); });
        }

        public async Task StartAsync()
        {
            _gateway.AddVehicle(1);
            await _rt.RecoverAsync();
            await _gateway.RecoverAsync();
            await _rt.RegisterVehicleAsync(1, "m", new Pose(1, Other, TravelAxis.Main));
        }

        public async Task RunUntilAsync(Func<bool> done)
        {
            for (int i = 0; i < 600 && !done(); i++)
            {
                _clock.Advance(500);
                Car.Step();
                _gateway.PostStatus(1, Codec.Decode(GalaxisCodec.EncodeStatus(Car.Status()))!);
                await Task.Delay(8);
                await _rt.PumpAsync();
                _now = (await _rt.QueryAsync()).NowTick;
                await Coordinator.TickAsync(_now);
                await _bridge.TickAsync();
            }
            if (!done())
                throw new InvalidOperationException("没有等到结果：" + string.Join(" / ", Store.All().Select(j => $"{j.JobId} {j.Status} 车{j.ClaimedBy}")) + "；车做完 " + string.Join(",", Car.Done) + $"，回 3 {Car.Rejected} 次；"
                    + string.Join(" / ", Coordinator.AlarmsSnapshot().TakeLast(5).Concat(_bridge.Events.TakeLast(8))));
        }

        public async ValueTask DisposeAsync() { await Coordinator.StopAsync(); await _gateway.DisposeAsync(); await _rt.DisposeAsync(); }
    }

    /// <summary>假车：一拍收到、一拍做完</summary>
    private sealed class CarSim(GalaxisWireMap wire, int cell) : IVehicleLink
    {
        private readonly object _lock = new();
        private GalaxisCodec.Command? _task;
        private int _seq, _no, _result, _cell = cell;
        private bool _cargo;
        public bool Raised; public int Rejected;
        public readonly HashSet<int> Goods = [];
        public readonly List<byte> Done = [];
        public event Action<int, byte[]>? FrameReceived { add { } remove { } }
        public event Action<int>? Disconnected { add { } remove { } }

        public Task SendAsync(int rmsId, byte[] frame, CancellationToken ct = default)
        {
            var c = GalaxisCodec.DecodeCommand(frame)!;
            lock (_lock)
            {
                if (c.TaskNo == 0 || c.TaskNo == _no) return Task.CompletedTask;
                bool ok = c.TaskType switch
                {
                    Types.Lift => !Raised && !_cargo && c.HasRack == 0,
                    Types.Lower => Raised && c.HasRack == 1,
                    _ => c.HasRack == (_cargo ? 1 : 0) && Raised == _cargo,
                };
                _no = c.TaskNo;
                if (ok) { _task = c; _result = 1; } else { Rejected++; _result = 3; }
            }
            return Task.CompletedTask;
        }

        public void Step()
        {
            lock (_lock)
            {
                if (_task is not { } c) return;
                if (c.TaskType == Types.Lift) { Raised = true; _cargo = Goods.Remove(_cell); }
                else if (c.TaskType == Types.Lower) { Raised = false; if (_cargo) Goods.Add(_cell); _cargo = false; }
                else _cell = wire.ToCell(c.Ex, c.Ey, c.Ez)!.Value;
                Done.Add(c.TaskType);
                _task = null; _result = 0;
            }
        }

        public GalaxisCodec.Status Status()
        {
            lock (_lock)
            {
                var (x, y, z) = wire.ToCar(_cell);
                _seq = _seq % 255 + 1;
                return new(_seq, 1, 1, _no, _result, x, y, z, 0, GalaxisCodec.Barcode(0, x, y, z), _task == null ? 1 : 2, Raised ? 1 : 0, 0x24, 0,
                    _cargo || (!Raised && Goods.Contains(_cell)) ? 0 : 1, 90, new byte[15], 0, 0);
            }
        }
    }

    /// <summary>假业务表 rms_tasks</summary>
    private sealed class Table(CellCodeIndex codes) : IBusinessTaskPort
    {
        private readonly Dictionary<long, BusinessTask> _rows = [];
        public readonly List<long> Picked = [], Done = [];
        public readonly Dictionary<long, string> Failed = [];
        public void Add(long no, int from, int to, int status = 0) => _rows[no] = new(no, no, 3, status, codes.CodeOf(from)!, codes.CodeOf(to)!, "C", 0, DateTime.Now, 0, null);
        public void Set(long no, Func<BusinessTask, BusinessTask> change) => _rows[no] = change(_rows[no]);
        public bool Has(long no) => _rows.ContainsKey(no);
        public string? Job(long no) => _rows[no].JobId;
        public int Rms(long no) => _rows[no].RmsId;
        public Task<IReadOnlyList<BusinessTask>> ScanAsync() => Task.FromResult<IReadOnlyList<BusinessTask>>(_rows.Values.ToList());
        public Task<bool> BindJobAsync(long no, string jobId) { Set(no, r => r with { JobId = jobId }); return Task.FromResult(true); }
        public Task UpdateProgressAsync(long no, int status, int rms) { Set(no, r => r with { Status = status, RmsId = rms }); return Task.CompletedTask; }
        public Task StartedAsync(BusinessTask t) => Task.CompletedTask;
        public Task PickedUpAsync(BusinessTask t) { Picked.Add(t.TaskNo); return Task.CompletedTask; }
        public Task DroppedAsync(BusinessTask t) => Task.CompletedTask;
        public Task FailedAsync(BusinessTask t, string reason) { Failed[t.TaskNo] = reason; return Task.CompletedTask; }
        public Task SetCellLoadedAsync(string code, bool loaded) => Task.CompletedTask;
        public Task FinishAsync(BusinessTask t, int rms) { _rows.Remove(t.TaskNo); Done.Add(t.TaskNo); return Task.CompletedTask; }
        public Task CancelledAsync(BusinessTask t) { _rows.Remove(t.TaskNo); return Task.CompletedTask; }
    }

    private sealed class Clock : IClock
    {
        private long _ticks = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc).Ticks;
        public DateTime UtcNow => new(Interlocked.Read(ref _ticks), DateTimeKind.Utc);
        public void Advance(int ms) => Interlocked.Add(ref _ticks, ms * TimeSpan.TicksPerMillisecond);
    }

    private sealed class TaskStore : IDeviceTaskStore
    {
        private readonly Dictionary<long, DeviceTask> _rows = [];
        public Task SaveAsync(DeviceTask t) { lock (_rows) _rows[t.TaskId] = t; return Task.CompletedTask; }
        public Task<IReadOnlyList<DeviceTask>> LoadByVehicleAsync(int rmsId) { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.RmsId == rmsId).ToList()); }
        public Task<IReadOnlyList<DeviceTask>> LoadActiveAsync() { lock (_rows) return Task.FromResult<IReadOnlyList<DeviceTask>>(_rows.Values.Where(t => t.IsActive).ToList()); }
        public Task ClearAsync() { lock (_rows) _rows.Clear(); return Task.CompletedTask; }
    }
}
