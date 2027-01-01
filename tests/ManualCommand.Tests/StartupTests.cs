using System.Collections.Concurrent;
using Kean.Domain;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Repositories;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Services;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Vehicles;
using Kean.Infrastructure.Connection.Kernel.FourWay;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>启动顺序、启动失败的回收、写库限时、重启后读回来的数，以及消息循环出错不停。真实的装配工厂和存储，仓储是假的，不连数据库、不连设备。</summary>
static class StartupTests
{
    private const int W = 6, H = 3;

    public static async Task RunAsync(Action<bool, string> check)
    {
        // ---------- 起不来的后端不能动写权 ----------
        var closed = await StartAsync(new Db(), listening: false);
        check(closed.Error?.Contains("没有在监听") == true && !closed.Db.TookWriter, $"链路没有在监听：不取写权就停下（{closed.Error}）");

        var badCharge = await StartAsync(new Db(), configure: o => { o.Charging.ChargeThreshold = 58; o.Charging.SwapSoc = 55; });
        check(badCharge.Error is { } e1 && !badCharge.Db.TookWriter && e1.Contains("SwapSoc = 55") && e1.Contains("ChargeThreshold = 58") && e1.Contains("Kernel:Charging"),
            $"充电配置不对：不取写权就停下，说清哪两个数、改哪里（{badCharge.Error}）");

        var badDict = await StartAsync(new Db(), configure: o => o.Charging.ChargeThreshold = null, dict: new() { ["不分配任务的电量"] = "60" });
        check(badDict.Error is { } e2 && !badDict.Db.TookWriter && e2.Contains("SwapSoc = 60") && e2.Contains("ChargeThreshold = 60") && e2.Contains("不分配任务的电量"),
            $"低电量线来自旧字典：说清是哪个字典项（{badDict.Error}）");

        var badLayer = await StartAsync(new Db(), configure: o => { o.Layer.NoCarWaitSeconds = 30; o.Layer.DebounceSeconds = 60; });
        check(badLayer.Error is { } e3 && !badLayer.Db.TookWriter && e3.Contains("NoCarWaitSeconds = 30") && e3.Contains("DebounceSeconds = 60") && e3.Contains("Kernel:Layer"),
            $"换层配置不对：同样先停下并说清（{badLayer.Error}）");

        var ok = await StartAsync(new Db());
        check(ok.Error is null && ok.Db.TookWriter, "链路和配置都对：照常取写权、启动" + (ok.Error is null ? "" : "，却报 " + ok.Error));

        // ---------- 启动失败时停掉投影写循环 ----------
        var db = new Db();
        await SeedVehicleAsync(db);
        int writes = 0;
        var broken = await StartAsync(db, projection: () => { Interlocked.Increment(ref writes); throw new TimeoutException("测试：旧表写不进去"); },
            open: async frame => { frame(1, []); for (int i = 0; i < 500 && Volatile.Read(ref writes) == 0; i++) await Task.Delay(10); throw new InvalidOperationException("测试：打开链路失败"); });
        int stopped = Volatile.Read(ref writes);
        await Task.Delay(400);
        check(broken.Error == "测试：打开链路失败" && stopped > 0 && Volatile.Read(ref writes) == stopped, $"最后一步失败：投影循环停掉，不再写旧表（停下时写过 {stopped} 次，之后 {Volatile.Read(ref writes) - stopped} 次）");

        // ---------- 每个事务都先设上限 ----------
        var timed = new Db();
        var store = new PersistentKernelStore(new WorkUnit<IKernelRuntimeRepository>(timed.Repo), new KernelOptions { StoreTimeoutMs = 4200 });
        await store.AcquireWriterAsync("w");
        string acquire = timed.Take();
        await store.LoadAsync();
        string load = timed.Take();
        await store.TakeRouteSeqAsync();
        string seq = timed.Take();
        await store.SaveClaimFenceAsync(new ClaimFenceRecord("RMS-1", 1, DateTime.UtcNow));
        string write = timed.Take();
        check(new[] { acquire, load, seq, write }.All(x => x.StartsWith("SetCommandTimeout 5,")), $"取写权、读库、取路线号、写库都先按 StoreTimeoutMs 设上限（{acquire.Split(',')[0]} / {load.Split(',')[0]}）");

        var calls = new List<string>();
        var sink = new PersistentKernelAuditSink(new WorkUnit<IKernelAuditRepository>(Fake.Of<IKernelAuditRepository>((name, args) =>
        {
            calls.Add(name == "SetCommandTimeout" ? $"{name} {args[0]}" : name);
            return null;
        })), new KernelOptions { StoreTimeoutMs = 4200 });
        async Task<string> FirstAsync(Task work) { await work; string first = calls[0]; calls.Clear(); return first; }
        var firsts = new[]
        {
            await FirstAsync(sink.WriteAuditAsync(new TestAudit())),
            await FirstAsync(sink.WriteAlarmAsync(new Alarm(DateTime.UtcNow, AlarmLevel.Warning, AlarmKind.InvariantViolated, null, "测试"))),
            await FirstAsync(sink.ClearAlarmsAsync(1, null, DateTime.UtcNow)),
        };
        check(firsts.All(x => x == "SetCommandTimeout 5"), "写审计、写告警、告警复位也按 StoreTimeoutMs 设上限，不拖住排在后面的许可推送：" + string.Join(" / ", firsts));

        await LostAsync(check);
        await LedgerCellAsync(check);
        await NewMapAsync(check);
        await LoopAsync(check);
        await UnreportedAsync(check);
    }

    /// <summary>停机前已经记过一次“查不到请求”的作业：重启后重新数，不会第一拍就收尾</summary>
    private static async Task LostAsync(Action<bool, string> check)
    {
        var start = new DateTime(2026, 12, 26, 8, 0, 0, DateTimeKind.Utc);
        var row = new KernelJobModel
        {
            site_id = "SXC", job_id = "RMS-1", kind = "Transport", status = "Dispatched", active = true, pickup_layer = 1, dropoff_layer = 1, requirement_json = "{}",
            order_time_utc = start, job_version = 4, claim_version = 1, segment = 1, claimed_by = 1, request_id = "R",
            status_since_utc = start.AddSeconds(-90), queued_since_utc = start.AddSeconds(-80), unknown_since_utc = start.AddSeconds(-70), lost_since_utc = start.AddSeconds(-60),
        };
        var jobs = new PersistentJobStore(new WorkUnit<IKernelJobRepository>(Fake.Of<IKernelJobRepository>((name, _) =>
            name == nameof(IKernelJobRepository.GetActiveJobsAsync) ? new List<KernelJobModel> { row } : null)), new KernelOptions());
        jobs.BindClock(t => start.AddSeconds(t), u => (int)(u - start).TotalSeconds);
        await jobs.LoadAsync();
        check(jobs.Get("RMS-1") is { Status: JobStatus.Dispatched, LostSinceTick: null, StatusSinceTick: -90, QueuedSinceTick: -80, UnknownSinceTick: -70 },
            $"重启加载作业：“查不到请求”的计时清空，别的计时接着算（丢失计时 {jobs.Get("RMS-1")?.LostSinceTick?.ToString() ?? "空"}）");
    }

    /// <summary>移动请求账本：目标层配层内格号；重启只认完整记录，不受这一列影响</summary>
    private static async Task LedgerCellAsync(Action<bool, string> check)
    {
        var map = MapOf(1, 2);
        int goal = map.GlobalOf(2, 4);
        var db = new Db();
        var (rt, _) = await RuntimeAsync(db, map, map.GlobalOf(2, 0));
        await rt.SubmitMoveAsync(MoveAdmission.Manual, 1, goal, requestId: "R-1");
        var row = await db.UntilAsync(() => db.Moves.GetValueOrDefault("R-1"));
        await rt.DisposeAsync();
        check(row is { goal_layer: 2, goal_cell_idx: 4 }, $"移动请求账本写第 {row?.goal_layer} 层、层内格号 {row?.goal_cell_idx}（全局格 {goal}）");

        var store = new PersistentKernelStore(new WorkUnit<IKernelRuntimeRepository>(db.Repo), new KernelOptions());
        store.Bind(map, 1, 1);
        check((await store.LoadAsync()).MoveRequests.Single(m => m.RequestId == "R-1").GoalCell == goal, "重启读回来的目标格还是全局格号");
    }

    /// <summary>换地图：库里只留和 WCS_CELL 一致的一份；格号变了，启动时先清旧格号的运行记录再读库，只改格子属性的不清</summary>
    private static async Task NewMapAsync(Action<bool, string> check)
    {
        SiteConfigModel? config = null;
        List<SiteCellModel> saved = [];
        var kept = new List<long>();
        List<KernelWcsCellModel> source = [];
        var service = new SiteMapService(Fake.Of<ISiteMapRepository>((name, args) =>
        {
            switch (name)
            {
                case nameof(ISiteMapRepository.GetActiveSourceCellsAsync): return source;
                case nameof(ISiteMapRepository.GetAllDictItemsAsync): return new List<KernelDictModel>();
                case nameof(ISiteMapRepository.GetLatestConfigForUpdateAsync): return config;
                case nameof(ISiteMapRepository.GetCellsByBuildAsync): return saved;
                case nameof(ISiteMapRepository.SavePublicationAsync): config = (SiteConfigModel)args[0]!; saved = [.. (IReadOnlyList<SiteCellModel>)args[1]!]; return null;
                case nameof(ISiteMapRepository.DeleteOtherBuildsAsync): kept.Add((long)args[1]!); return null;
                default: return null;
            }
        }), new KernelOptions(), NullLogger<SiteMapService>.Instance, Fake.Of<IVehicleModelProvider>((_, _) => new FourWayModelAdapter("m")));
        async Task<SitePublication> PublishAsync(int width, int type = 1)
        {
            source = [.. from y in Enumerable.Range(1, 3) from x in Enumerable.Range(1, width)
                         select new KernelWcsCellModel { CellCode = $"01-{x:00}-{y:00}", FZ = 1, FX = x, FY = y, CellType = x == 1 && y == 1 ? type : 1 }];
            return await service.PublishAsync(new SiteMapOptions(), "测试");
        }
        var first = await PublishAsync(4);
        var same = await PublishAsync(4);
        var edited = await PublishAsync(4, type: -1);
        var wider = await PublishAsync(6);
        check(first is { BuildId: 1, Reused: false, Renumbered: false } && same is { BuildId: 1, Reused: true, Renumbered: false }, "第一次发布、内容没变：不算换格号");
        check(edited is { BuildId: 2, Reused: false, Renumbered: false }, "只停用一个格：重新发布，格号没变");
        check(wider is { BuildId: 3, Renumbered: true }, "地图加宽：同一个格号换了格码，算格号变了");
        check(kept.SequenceEqual([1L, 1L, 2L, 3L]), $"每次发布后只留最新的一份（{string.Join("、", kept)}）");

        var old = new Db();
        await SeedVehicleAsync(old);
        var keep = await StartAsync(old);
        check(keep.Error is null && old.Vehicles.ContainsKey(1) && !old.Take().Contains(nameof(IKernelRuntimeRepository.ClearForNewMapAsync)), "格号没变：车的位置照常恢复，不清");
        var moved = await StartAsync(old, renumbered: true);
        string calls = old.Take();
        int clear = calls.IndexOf(nameof(IKernelRuntimeRepository.ClearForNewMapAsync), StringComparison.Ordinal), load = calls.IndexOf(nameof(IKernelRuntimeRepository.LoadRawSnapshotAsync), StringComparison.Ordinal);
        check(moved.Error is null && clear >= 0 && clear < load && old.Vehicles.IsEmpty, $"格号变了：先清旧记录再读库，旧位置不恢复（{moved.Error}）");
    }

    /// <summary>配置了但从没上报过位置的车：状态里列出来，页面提示用</summary>
    private static async Task UnreportedAsync(Action<bool, string> check)
    {
        static async Task<string> Names(KernelHost host) => string.Join("、", (await KernelStatus.OfAsync(host)).Unreported);
        var (rt, io) = await RuntimeAsync(new Db(), MapOf(1), 0);   // 1 号车已登记
        await using var _ = rt;
        var link = new VehicleLinkSession { Link = Fake.Of<IVehicleLink>((_, _) => null), DeviceNos = new Dictionary<int, int> { [5] = 5, [1] = 1, [3] = 3 }, OpenAsync = () => Task.CompletedTask, CloseAsync = () => Task.CompletedTask };
        var map = MapOf(1);
        var pub = new SitePublication(1, 1, map, new CellCodeIndex(map.Cells.Select(c => ($"01-{c.X:00}-{c.Y:00}", c.CellIdx))), false, []);
        var host = new KernelHost();
        string off = await Names(host);
        host.Attach((KernelSession)typeof(KernelSession).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Single()
            .Invoke([KernelMode.Active, pub, rt, null, link, new SystemClock(), new MemoryStream(), null]));
        string first = await Names(host);
        check(off == "" && first == "3、5", $"配置了但没上报过位置的车列出来，登记过的不列；内核没启动时为空（{first}；没启动：{(off == "" ? "空" : off)}）");
        await rt.RegisterVehicleAsync(3, "m", new Pose(1, 2, TravelAxis.Main));
        io.Report(3, 2);
        string then = await Names(host);
        io.GoOffline(3);
        bool lost = (await rt.QueryAsync()).Vehicles.Single(v => v.RmsId == 3).State == VehicleState.Offline;
        string after = await Names(host);
        check(then == "5" && lost && after == "5", $"上报登记后就不列了，以后断线也不再列：它的格一直占着（上报后 {then}，断线后 {after}）");
    }

    /// <summary>处理一条消息时连收尾、告警都抛错：这条照样有回音，循环不停，后面的消息照常处理</summary>
    private static async Task LoopAsync(Action<bool, string> check)
    {
        var clock = new FailingClock();
        var io = new FakeVehicles();
        var rt = new SiteRuntime(MapOf(1), [new FourWayModelAdapter("m")], io, io, clock);
        bool answered = true, alive = true, told = false;
        for (int n = 0; n < W * H && answered && alive; n++)   // 登记一台车要取好几次时间：从第几次开始出错逐个试，总有一次正好坏在收尾和它的告警上
        {
            clock.Fail(n, 2);
            try { await rt.RegisterVehicleAsync(n + 1, "m", new Pose(0, n, TravelAxis.Main)).WaitAsync(TimeSpan.FromSeconds(3)); }
            catch (TimeoutException ex) when (ex.Message != FailingClock.Text) { answered = false; }
            catch { }
            clock.Fail(0, 0);
            try { told |= (await rt.QueryAsync().WaitAsync(TimeSpan.FromSeconds(3))).Alarms.Any(a => a.Level == AlarmLevel.Critical && a.Message.Contains("循环")); }
            catch (TimeoutException) { alive = false; }
        }
        check(answered && alive, $"处理一条消息时收尾和告警都出错：{(answered ? "调用方有回音" : "调用方一直等")}，{(alive ? "循环接着处理后面的消息" : "循环停了")}");
        check(told, "消息循环兜住异常时记一条严重告警");
        await rt.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ==================== 装配 ====================

    private sealed record Started(string? Error, Db Db);

    /// <summary>用真实的装配工厂起一次内核，起来了就马上关掉；返回没起来的原因</summary>
    private static async Task<Started> StartAsync(Db db, bool listening = true, Action<KernelOptions>? configure = null, Dictionary<string, string>? dict = null,
                                                  Action? projection = null, Func<Action<int, byte[]>, Task>? open = null, bool renumbered = false)
    {
        var options = new KernelOptions { Mode = KernelMode.Active, AutoRecoverOnReconnect = true };
        options.Gateway.OfflineMs = 100;
        options.Gateway.TimerMs = 20;
        options.Projection.PeriodMs = 50;
        configure?.Invoke(options);
        var map = MapOf(1);
        var maps = new Maps(new SitePublication(1, 1, map, new CellCodeIndex(map.Cells.Select(c => ($"01-{c.X:00}-{c.Y:00}", c.CellIdx))), !renumbered, [], renumbered), dict ?? []);
        var jobRepo = Fake.Of<IKernelJobRepository>((name, _) => name switch
        {
            nameof(IKernelJobRepository.GetActiveJobsAsync) => new List<KernelJobModel>(),
            nameof(IKernelJobRepository.GetChargeEndsAsync) => new List<ChargeEnd>(),
            _ => null,
        });
        var taskRepo = Fake.Of<IDeviceTaskRepository>((name, _) => name == nameof(IDeviceTaskRepository.GetActiveAsync) ? new List<DeviceTaskModel>() : null);
        var store = new PersistentKernelStore(new WorkUnit<IKernelRuntimeRepository>(db.Repo), options);
        var stores = new KernelSessionStores(store, new PersistentDeviceTaskStore(new WorkUnit<IKernelRuntimeRepository, IDeviceTaskRepository>(db.Repo, taskRepo), store, options),
            new PersistentJobStore(new WorkUnit<IKernelJobRepository>(jobRepo), options));
        var scope = Fake.Of<IScoped<KernelSessionStores>>((_, _) => stores);
        Action<int, byte[]> frame = (_, _) => { };   // 收到一台车的一帧
        var status = new VehicleStatus(1, 0, VehicleTaskResult.Success, 0, 0, VehicleRunState.Ready, false, LoadState.Empty, false, false, 80, [], 0, 1);
        var link = new VehicleLinkSession
        {
            Link = Fake.Of<IVehicleLink>((name, args) => { if (name == "add_FrameReceived") frame = (Action<int, byte[]>)args[0]!; return null; }), DeviceNos = new Dictionary<int, int> { [1] = 1 }, IsListening = () => listening, CloseAsync = () => Task.CompletedTask,
            OpenAsync = () => open?.Invoke(frame) ?? (listening ? Task.CompletedTask : Task.FromException(new InvalidOperationException("没有在监听"))),
        };
        var factory = new KernelSessionFactory(NullLogger<KernelSessionFactory>.Instance, options, maps, Fake.Of<IScopeFactory<KernelSessionStores>>((_, _) => scope),
            Fake.Of<IKernelAuditSink>((_, _) => null), Fake.Of<IVehicleLinkProvider>((_, _) => link),
            Fake.Of<IVehicleModelProvider>((name, _) => name == nameof(IVehicleModelProvider.CreateAdapter) ? new FourWayModelAdapter("m") : Fake.Of<IVehicleCodec>((call, _) => call == nameof(IVehicleCodec.Decode) ? status : null)),
            Fake.Of<ILiftServiceProvider>((_, _) => null), Fake.Of<IBusinessTaskPort>((_, _) => null), Fake.Of<IStationCheckPort>((_, _) => null),
            Fake.Of<IKernelProjectionSink>((_, _) => { projection?.Invoke(); return new ProjectionWriteResult([], 0); }), new DefaultKernelPolicyFactory(),
            new LegacyDictConfigAdapter(maps, options, NullLogger<LegacyDictConfigAdapter>.Instance));
        try
        {
            await (await factory.BuildAsync(KernelMode.Active, "测试", default)).DisposeAsync();
            return new(null, db);
        }
        catch (Exception ex) { return new(ex.GetBaseException().Message, db); }
    }

    private static SiteMap MapOf(params int[] layers) => new(W, H,
        Enumerable.Range(0, layers.Length * W * H).Select(i => new CellMeta(i, i % (W * H) % W, i % (W * H) / W, CellType.Road)).ToArray(), Layers: layers, Layer: layers[0]);

    private static async Task<(SiteRuntime, FakeVehicles)> RuntimeAsync(Db db, SiteMap map, int cell)
    {
        var store = new PersistentKernelStore(new WorkUnit<IKernelRuntimeRepository>(db.Repo), new KernelOptions());
        store.Bind(map, 1, 1);
        var io = new FakeVehicles();
        var rt = new SiteRuntime(map, [new FourWayModelAdapter("m")], io, io, new SystemClock(), store);
        await rt.RecoverAsync();
        await rt.RegisterVehicleAsync(1, "m", new Pose(map.LayerOf(cell), cell, TravelAxis.Main));
        io.Report(1, cell);
        return (rt, io);
    }

    private static async Task SeedVehicleAsync(Db db)
    {
        var (rt, _) = await RuntimeAsync(db, MapOf(1), 0);
        await db.UntilAsync(() => db.Vehicles.GetValueOrDefault(1));
        await rt.DisposeAsync();
        db.Take();
    }

    // ==================== 替身 ====================

    /// <summary>内核运行库：场地行、车辆行、请求账本记在内存里，并按先后记下每次调用</summary>
    private sealed class Db
    {
        private readonly ConcurrentQueue<string> _calls = new();
        private SiteRuntimeModel? _site;
        public ConcurrentDictionary<int, VehicleRuntimeModel> Vehicles { get; } = new();
        public ConcurrentDictionary<string, MoveRequestModel> Moves { get; } = new();
        public IKernelRuntimeRepository Repo { get; }

        public Db() => Repo = Fake.Of<IKernelRuntimeRepository>((name, args) =>
        {
            _calls.Enqueue(name == nameof(IKernelRuntimeRepository.SetCommandTimeout) ? $"{name} {args[0]}" : name);
            switch (name)
            {
                case nameof(IKernelRuntimeRepository.GetSiteRuntimeAsync): return _site;
                case nameof(IKernelRuntimeRepository.InsertSiteRuntimeAsync) or nameof(IKernelRuntimeRepository.UpdateSiteRuntimeAsync): _site = (SiteRuntimeModel)args[0]!; return null;
                case nameof(IKernelRuntimeRepository.ClearForNewMapAsync): Vehicles.Clear(); Moves.Clear(); return null;
                case nameof(IKernelRuntimeRepository.VehicleExistsAsync): return Vehicles.ContainsKey((int)args[1]!);
                case nameof(IKernelRuntimeRepository.InsertVehicleAsync): var add = (VehicleRuntimeModel)args[0]!; Vehicles[add.rms_id] = add; return null;
                case nameof(IKernelRuntimeRepository.TryUpdateVehicleAsync):
                    var row = (VehicleRuntimeModel)args[0]!;
                    if (!Vehicles.ContainsKey(row.rms_id)) return false;
                    Vehicles[row.rms_id] = row;
                    return true;
                case nameof(IKernelRuntimeRepository.UpsertMoveRequestAsync): var move = (MoveRequestModel)args[0]!; Moves[move.request_id] = move; return true;
                case nameof(IKernelRuntimeRepository.GetClaimFencesAsync): return Array.Empty<ClaimFenceModel>();
                case nameof(IKernelRuntimeRepository.GetOpenMoveRequestsAsync): return Moves.Values.ToArray();
                case nameof(IKernelRuntimeRepository.LoadRawSnapshotAsync): return new KernelRawSnapshotData(Vehicles.Values.ToArray(), [], [], [], []);
                default: return null;
            }
        });

        /// <summary>有没有动过写权（写过场地行）</summary>
        public bool TookWriter => _site is not null;

        /// <summary>取走到现在为止的调用，逗号隔开</summary>
        public string Take()
        {
            var list = new List<string>();
            while (_calls.TryDequeue(out var c)) list.Add(c);
            return string.Join(",", list) + ",";
        }

        public async Task<T?> UntilAsync<T>(Func<T?> read) where T : class
        {
            for (int i = 0; i < 300 && read() is null; i++) await Task.Delay(10);
            return read();
        }
    }

    private sealed class Maps(SitePublication publication, Dictionary<string, string> dict) : ISiteMapService
    {
        public Task<SitePublication> PublishAsync(SiteMapOptions options, string createdBy) => Task.FromResult(publication);
        public Task<SitePublication?> LoadAsync(long? buildId = null) => Task.FromResult<SitePublication?>(publication);
        public Task<IReadOnlyDictionary<string, string>> LoadDictAsync(IEnumerable<string> codes) => Task.FromResult<IReadOnlyDictionary<string, string>>(dict);
    }

    private sealed record TestAudit() : KernelAuditEvent(1, 1, DateTime.UtcNow, 1);

    /// <summary>先正常 skip 次、再连着 times 次取时间都抛错的时钟：内核哪一步都要用时间，用它让收尾和告警正好出错</summary>
    private sealed class FailingClock : IClock
    {
        public const string Text = "测试：取不到时间";
        private readonly object _lock = new();
        private int _skip, _times;
        public void Fail(int skip, int times) { lock (_lock) (_skip, _times) = (skip, times); }
        public DateTime UtcNow
        {
            get
            {
                lock (_lock)
                {
                    if (_skip > 0) _skip--;
                    else if (_times > 0) { _times--; throw new TimeoutException(Text); }
                }
                return DateTime.UtcNow;
            }
        }
    }

    private sealed class WorkUnit<TRepo>(TRepo repo) : IBackgroundWorkUnit<TRepo>
    {
        public Task<T> Execute<T>(Func<TRepo, Task<T>> work, bool replayable = false, CancellationToken ct = default) => work(repo);
        public Task Execute(Func<TRepo, Task> work, bool replayable = false, CancellationToken ct = default) => work(repo);
        public T ExecuteSync<T>(Func<TRepo, Task<T>> work, bool replayable = false) => work(repo).GetAwaiter().GetResult();
        public void ExecuteSync(Func<TRepo, Task> work, bool replayable = false) => work(repo).GetAwaiter().GetResult();
    }

    private sealed class WorkUnit<TFirst, TSecond>(TFirst first, TSecond second) : IBackgroundWorkUnit<TFirst, TSecond>
    {
        public Task<T> Execute<T>(Func<TFirst, TSecond, Task<T>> work, bool replayable = false, CancellationToken ct = default) => work(first, second);
        public Task Execute(Func<TFirst, TSecond, Task> work, bool replayable = false, CancellationToken ct = default) => work(first, second);
    }
}
