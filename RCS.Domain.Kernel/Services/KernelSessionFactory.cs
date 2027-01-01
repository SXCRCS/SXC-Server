using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Legacy;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
using Kean.Domain.Kernel.Strategies;
using Kean.Domain.Kernel.Strategies.Execution;
using Kean.Domain.Kernel.Strategies.Rules;
using Kean.Domain.Kernel.Strategies.Snapshot;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.Logging;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Kernel.Services;

/// <summary>
/// 内核运行会话装配工厂契约：将复杂的会话对象图构建、逆序失败清理、派车执行器 / 投影 / 自动登记接线从 StartKernelCommandHandler 中抽离。
/// </summary>
public interface IKernelSessionFactory
{
    // 创建地图的接口
    Task<KernelSession> BuildAsync(KernelMode mode, string operatorId, CancellationToken ct);
}

/// <summary>
/// 内核运行会话装配工厂实现。
/// </summary>
public sealed class KernelSessionFactory(
    ILogger<KernelSessionFactory> logger,
    KernelOptions options,
    ISiteMapService maps,
    IScopeFactory<KernelSessionStores> storeScopes,
    IKernelAuditSink audit,
    IVehicleLinkProvider links,
    IVehicleModelProvider vehicleModels,
    ILiftServiceProvider liftPorts,
    IBusinessTaskPort business,
    IStationCheckPort stations,
    IKernelProjectionSink projection,
    IKernelPolicyFactory policies,
    ILegacyDictConfigAdapter legacyDictConfig
) : IKernelSessionFactory
{
    /// <summary>
    /// 尝试构建一次内核运行会话；构建成功就返回，构建失败就逆序回收已经创建的资源，最后把原来的异常继续抛给调用方
    /// </summary>
    /// <param name="mode"></param>
    /// <param name="operatorId"></param>
    /// <param name="ct"></param>
    /// <returns></returns>
    public async Task<KernelSession> BuildAsync(KernelMode mode, string operatorId, CancellationToken ct)
    {
        var cleanup = new Stack<Func<ValueTask>>();
        try
        {
            return await BuildCoreAsync(mode, operatorId, cleanup, ct).ConfigureAwait(false);
        }
        catch
        {
            while (cleanup.Count > 0)
            {
                try { await cleanup.Pop()().ConfigureAwait(false); }
                catch (Exception e) { logger.LogWarning(DomainParameter.LogEventId, e, "内核启动失败后的回收出错。"); }
            }
            throw;
        }
    }

    /// <summary>"起点格码>终点格码"，分号隔开；格码写错的不启用，写告警日志</summary>
    private List<(int From, int To)> OneWayOf(string text, CellCodeIndex codes)
    {
        var list = new List<(int, int)>();
        foreach (var item in (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (item.Split('>', StringSplitOptions.TrimEntries) is [var a, var b] && codes.TryGetCell(a, out int from) && codes.TryGetCell(b, out int to)) list.Add((from, to));
            else logger.LogWarning(DomainParameter.LogEventId, "软单向配置 {Item} 写法不对或没有这个格，不启用；应为 起点格码>终点格码", item);
        return list;
    }

    private async Task<KernelSession> BuildCoreAsync(KernelMode mode, string op, Stack<Func<ValueTask>> cleanup, CancellationToken ct)
    {
        // 地图字典名与提升机清单由 Legacy 适配器填（提升机取 T_DEVICE_MAIN），发布地图与建提升机端口用同一份
        var mapOptions = await legacyDictConfig.BuildSiteMapOptionsAsync(options.Map).ConfigureAwait(false);
        var pub = await maps.PublishAsync(mapOptions, op).ConfigureAwait(false);
        foreach (var w in pub.Warnings) logger.LogWarning(DomainParameter.LogEventId, "地图发布告警：{Warning}", w);

        var map = pub.Map with { Evasion = options.Evasion, Config = KernelConfig.ForProduction(pub.Map.Config, options.DevicePortTimeoutMs, options.StoreTimeoutMs) with {
                                     AutoRecoverOnReconnect = options.AutoRecoverOnReconnect,
                                     RecoveryTimeoutTicks = Math.Max(0, options.RecoveryTimeoutTicks),
                                     OfflineMaintenanceTicks = options.AutoRecoverOnReconnect ? 0 : Math.Max(0, options.OfflineMaintenanceTicks),
                                 },
                                 ConfigVersion = Math.Max(1, pub.ConfigVersion) };   // 配置版本随地图进内核（提交准入核对），策略配置版本取同一个值

        var storeScope = storeScopes.Create();
        cleanup.Push(() => { storeScope.Dispose(); return ValueTask.CompletedTask; });
        var stores = storeScope.Service;
        stores.Bind(map, pub.BuildId, pub.ConfigVersion, pub.Renumbered);
        if (pub.Renumbered)
            logger.LogWarning(DomainParameter.LogEventId, "地图格号变了：旧地图的车位置、路线、占用、作业这次启动全部清掉，车按新地图上报位置后自动登记；没派车的业务单会重新入池，人工隔离的格要重新设。");

        var link = await links.CreateAsync(ct).ConfigureAwait(false);
        cleanup.Push(async () => await link.CloseAsync().ConfigureAwait(false));
        // 取写权会让正在用这个库的后端停写：自己起不来的（链路没在监听、配置不对）要在那之前就停下
        if (link.IsListening?.Invoke() == false)
            throw new InvalidOperationException("车辆链路没有在监听（车辆通讯还没启动、端口被占用或 Connections:Tcp:Server 配置无效），内核暂不启动。");

        var seerByCode = await maps.LoadSeerAsync().ConfigureAwait(false);
        var seer = new Dictionary<int, CellSeer>();
        int seerMissing = 0;
        foreach (var (code, v) in seerByCode)
        {
            if (pub.Codes.TryGetCell(code, out int cell)) seer[cell] = v; else seerMissing++;
        }
        if (seerMissing > 0) logger.LogWarning(DomainParameter.LogEventId, "WCS_CELL 有 {Count} 个格码不在已发布地图上，其实测坐标忽略。", seerMissing);
        var codec = vehicleModels.CreateCodec(map, link.DeviceNos, seer);

        var g = options.Gateway;
        var gwOptions = new VehicleGatewayOptions
        {
            AckTimeoutMs = g.AckTimeoutMs, MaxResend = g.MaxResend, OfflineMs = g.OfflineMs, SettleFrames = g.SettleFrames, IdleFrames = g.IdleFrames, MinSettleIntervalMs = g.MinSettleIntervalMs,
            StopEvidenceTimeoutMs = g.StopEvidenceTimeoutMs, PermitRetryMs = g.PermitRetryMs, TelemetryPeriodMs = g.TelemetryPeriodMs,
            MaxSegmentCells = g.MaxSegmentCells, TimerMs = g.TimerMs, Shadow = mode == KernelMode.Shadow,
            MailboxWarnDepth = g.MailboxWarnDepth, NoProgressMs = g.NoProgressMs, LiftResumeWaitMs = g.LiftResumeWaitMs,
        };
        var model = vehicleModels.CreateAdapter();
        var clock = new MonotonicClock();
        var lift = await liftPorts.CreateAsync(mapOptions.Lifts, ct).ConfigureAwait(false);
        if (lift == null && mapOptions.Lifts.Count > 0)
            logger.LogWarning(DomainParameter.LogEventId, "T_DEVICE_MAIN 有 {Count} 台提升机，但一台都没配设备号，本次不允许换层。", mapOptions.Lifts.Count);
        var cfg = mode == KernelMode.Active ? await BuildStrategyAsync(map, pub.Codes, lift != null).ConfigureAwait(false) : null;
        var gateway = new TcpVehicleGateway(map, model, codec, link.Link, stores.DeviceTasks, clock, gwOptions, lift: lift,
            log: s => logger.LogInformation(DomainParameter.LogEventId, "车辆网关：{Message}", s),
            warn: s => logger.LogWarning(DomainParameter.LogEventId, "车辆网关：{Message}", s));
        cleanup.Push(async () => await gateway.DisposeAsync().ConfigureAwait(false));
        foreach (var rms in link.DeviceNos.Keys) gateway.AddVehicle(rms);

        audit.CodeOf = pub.Codes.CodeOf;
        gateway.CodeOf = pub.Codes.CodeOf;
        var runtime = new SiteRuntime(map, new IVehicleAdapter[] { model }, gateway, gateway, clock, stores.Store, auditSink: audit);
        cleanup.Push(() => runtime.DisposeAsync());
        gateway.AttachPermitPort(runtime.PermitPort);

        await runtime.RecoverAsync().ConfigureAwait(false);
        await SyncLiftsAsync(runtime, mapOptions.Lifts).ConfigureAwait(false);
        var loadedCodes = await maps.LoadLoadedCellsAsync().ConfigureAwait(false);
        var loadedCells = new List<int>(loadedCodes.Count);
        foreach (var code in loadedCodes)
            if (pub.Codes.TryGetCell(code, out int cellIdx)) loadedCells.Add(cellIdx);
        await runtime.SetInitialGoodsStateAsync(loadedCells).ConfigureAwait(false);
        logger.LogInformation(DomainParameter.LogEventId, "内核货位有货态初始化完成：同步有货格 {Count} 个（源库命中 {Total} 个）。", loadedCells.Count, loadedCodes.Count);
        int adopted = await gateway.RecoverAsync().ConfigureAwait(false);
        var known = (await runtime.QueryAsync().ConfigureAwait(false)).Vehicles.Select(v => v.RmsId).ToHashSet();
        logger.LogInformation(DomainParameter.LogEventId, "内核恢复完成：库里车辆 {Vehicles} 台，取回活动设备任务 {Tasks} 条。", known.Count, adopted);
        foreach (var rms in known.Where(r => !link.DeviceNos.ContainsKey(r)))
            logger.LogWarning(DomainParameter.LogEventId, "库里的车 {Rms} 不在当前链路配置里（T_DEVICE_MAIN 没配这台四向车或已删除），它不会再有上报。", rms);

        var session = new KernelSession(mode, pub, runtime, gateway, link, clock, storeScope,
            log: s => logger.LogWarning(DomainParameter.LogEventId, "{Message}", s));

        if (cfg != null) await BuildDispatchAsync(session, cfg, map, model, clock, gateway, stores.Jobs, stores.Paused).ConfigureAwait(false);
        if (options.Projection.Enabled)
        {
            AttachProjection(session);
            cleanup.Push(() => session.Projection!.DisposeAsync());
        }
        if (options.AutoRegisterVehicles) HookAutoRegister(session, model.ModelId, known);

        await link.OpenAsync().ConfigureAwait(false);
        return session;
    }

    /// <summary>提升机停没停用以 T_DEVICE_MAIN 为准：内核库里留着的停用记录和它不一样的，启动时改成一样（内核没运行时人也会在页面上停用、启用）</summary>
    public static async Task SyncLiftsAsync(SiteRuntime runtime, IReadOnlyList<LiftOptions> lifts)
    {
        var stopped = (await runtime.QueryAsync().ConfigureAwait(false)).Leases.Where(l => l.Status == LeaseStatus.Quarantined && l.Resource.Kind == ResourceKind.Lift).Select(l => l.Resource.Id).ToHashSet();
        var disabled = lifts.Where(l => l.Disabled).Select(l => l.Id).ToHashSet();
        foreach (int id in disabled.Except(stopped)) await runtime.ManualAsync(new ManualCommand.QuarantineResource(Resource.Lift(id), "页面停用提升机")).ConfigureAwait(false);
        foreach (int id in stopped.Except(disabled)) await runtime.ManualAsync(new ManualCommand.ReleaseResourceQuarantine(Resource.Lift(id))).ConfigureAwait(false);
    }

    /// <summary>读出并校验派车、充电、换层配置，不对就抛错</summary>
    private async Task<StrategyConfig> BuildStrategyAsync(SiteMap map, CellCodeIndex codes, bool hasLift)
    {
        var baseCfg = StrategyConfig.Default(map.ConfigVersion);   // 与内核准入核对用的配置版本同源
        var charging = await legacyDictConfig.BuildChargingConfigAsync(baseCfg.Charging).ConfigureAwait(false);
        var layer = await legacyDictConfig.BuildLayerConfigAsync(
            baseCfg.Layer with { AllowChangeLayer = hasLift, LayerRebalanceEnabled = hasLift }, map, codes).ConfigureAwait(false);
        var o = options.Dispatch;
        var dispatch = baseCfg.Dispatch with
        {
            K = o.K, KMax = Math.Max(o.K, o.KMax), RetryIncompleteTicks = o.RetryIncompleteTicks, RetryWaitingTicks = o.RetryWaitingTicks,
            YieldIdleBlockers = o.YieldIdleBlockers, YieldGainSeconds = o.YieldGainSeconds,
            InOutRatio = InOutTurn.Parse(o.InOutRatio), MaxOutboundPerPort = options.Port.MaxOutboundPerPort,
        };
        if (dispatch.InOutRatio is null && !string.IsNullOrWhiteSpace(o.InOutRatio))
            logger.LogWarning(DomainParameter.LogEventId, "Kernel:Dispatch:InOutRatio 的 {Value} 写法不对，应为 入库:出库:移库，如 1:1:1；这次按下单先后派车。", o.InOutRatio);
        return (baseCfg with { Dispatch = dispatch, Charging = charging, Layer = layer }).Validate();
    }

    private async Task BuildDispatchAsync(KernelSession session, StrategyConfig cfg, SiteMap map, IVehicleAdapter model, IClock clock, TcpVehicleGateway gateway, IPersistentJobStore sessionJobs, bool paused)
    {
        var runtime = session.Runtime;
        sessionJobs.BindClock(runtime.UtcOfTick, runtime.TickOfUtc);
        await runtime.SetPortsAsync(new HashSet<string>()).ConfigureAwait(false);   // 刚启动，站台还没有检测结果：先不许开进站台口
        int loaded = await sessionJobs.LoadAsync().ConfigureAwait(false);
        var telemetry = new TelemetryStore();
        long seq = 0;
        gateway.Telemetry += e => telemetry.Report(e.RmsId, e.BatteryPercent, clock.UtcNow, Interlocked.Increment(ref seq), e.Charging);

        var chargers = ChargersOf(map, session.Publication.Codes);
        if (cfg.Layer.MaxVehicles is { } caps && map.Layers is { Count: > 1 } ls && ls.All(caps.ContainsKey) && ls.Sum(l => caps[l]) <= session.Link.DeviceNos.Count)
            logger.LogWarning(DomainParameter.LogEventId, "各层车数上限加起来是 {Sum} 台，不多于车数 {Count} 台：车停满后没有一层有空名额，车会换不了层，请调大。",
                ls.Sum(l => caps[l]), session.Link.DeviceNos.Count);
        if (cfg.Charging.Enabled && chargers.Count == 0)
            logger.LogWarning(DomainParameter.LogEventId, "内核充电已启用，但地图上没有充电格（Kernel:Map:ChargerDicts 未配或字典为空），车不会被派去充电。");

        var builder = new StrategySnapshotBuilder(options.SiteId, runtime, map, () => cfg, sessionJobs, telemetry,
            session.Link.DeviceNos.Keys.Select(r => new VehicleProfile(r)), chargers, () => clock.UtcNow);
        var moves = new KernelMoveGateway(runtime);   // 准入依据由内核按地图 / 配置版本 / 车辆依据指纹自行核对，网关只做翻译
        var models = new Dictionary<string, IVehicleAdapter> { [model.ModelId] = model };
        var coordinator = new DispatchCoordinator(options.SiteId, cfg, map, models, sessionJobs, moves, builder,
            policies.CreateDispatchPolicy(cfg), policies.CreateChargingPolicy(cfg), () => clock.UtcNow,
            chargeCounts: await sessionJobs.LoadChargeCountsAsync().ConfigureAwait(false))
        {
            OnAlarm = s => logger.LogWarning(DomainParameter.LogEventId, "派车执行器：{Message}", s),
            TasksOfJob = gateway.Store.LoadByJobAsync,
            OnManualCheck = runtime.RaiseManualCheckAsync,
            LiftBlockedOf = rms => gateway.View(rms)?.LiftBlocked,
            LiftWaitOf = rms => gateway.View(rms)?.LiftWait,
            DropLiftWait = gateway.DropLiftWait,
            CodeOf = session.Publication.Codes.CodeOf,
            CheckStations = true,
            DispatchPaused = paused,
            OneWay = OneWayOf(options.Evasion.OneWay, session.Publication.Codes),
        };

        var bridge = new BusinessBridge(map, session.Publication.Codes, business, sessionJobs, coordinator, moves,
            (rms, kind, at, claim) => gateway.ServiceAsync(rms, kind, at, claim), async () => (await runtime.QueryAsync().ConfigureAwait(false)).Vehicles, () => session.NowTick, () => clock.UtcNow, options.Bridge,
            info: s => logger.LogInformation(DomainParameter.LogEventId, "业务桥接：{Message}", s),
            warn: s => logger.LogWarning(DomainParameter.LogEventId, "业务桥接：{Message}", s),
            onGoodsChanged: (cell, hasGoods) => runtime.SetGoodsStateAsync(cell, hasGoods),
            stations: stations);
        session.AttachDispatch(coordinator, sessionJobs, moves, bridge, cfg, chargers);
        if (paused) logger.LogWarning(DomainParameter.LogEventId, "停机前已暂停派车，启动后保持暂停，请在调度页点恢复派车。");

        logger.LogInformation(DomainParameter.LogEventId, "派车执行器已组装：加载未结束作业 {Jobs} 条（策略配置版本 {Version}，充电 {Charging}，触发 {Low}% / 结束 {Full}%，充电位 {Chargers} 个）。",
            loaded, cfg.Version, cfg.Charging.Enabled ? "开" : "关", cfg.Charging.ChargeThreshold, cfg.Charging.ResumeThreshold, chargers.Count);
        if (cfg.Layer.LayerRebalanceEnabled)
            logger.LogInformation(DomainParameter.LogEventId, "自动调车已启用：评估周期 {Period} 秒，防抖 {Debounce} 秒，到层后至少停留 {Stay} 秒，允许换层电量 {Soc}，有避让点的层 {Layers} 个。",
                cfg.Layer.EvalPeriodSeconds, cfg.Layer.DebounceSeconds, cfg.Layer.MinStaySeconds, cfg.Layer.AllowChangeLayerSoc?.ToString() ?? "未配",
                cfg.Layer.FreeParkingCells?.Count ?? 0);
    }

    public static IReadOnlyList<ChargerConfig> ChargersOf(SiteMap map, CellCodeIndex codes) =>
        map.Cells.Where(c => c.Type == CellType.Charger)
            .Select(c => new ChargerConfig(codes.CodeOf(c.CellIdx) ?? $"CH-{c.CellIdx}", map.LayerOf(c.CellIdx), c.CellIdx, TravelAxis.Cross))
            .ToList();

    private void AttachProjection(KernelSession session)
    {
        var writer = new ProjectionWriter(options.SiteId, session.Publication, session.Mode, projection,
            rms => session.Gateway.View(rms)?.LastTaskNo ?? 0,
            () =>
            {
                if (session.Jobs == null) return null;
                HashSet<int>? set = null;
                foreach (var j in session.Jobs.All())
                {
                    if (j.Kind == IntentKind.Charging && j.Status == JobStatus.InService && j.ClaimedBy is int r)
                        (set ??= new HashSet<int>()).Add(r);
                }
                return set;
            },
            options.Projection.PeriodMs,
            warn: s => logger.LogWarning(DomainParameter.LogEventId, "{Message}", s),
            faultCodeOf: rms => session.Gateway.View(rms)?.FaultCode ?? 0);
        session.Runtime.SnapshotPublished += writer.OnSnapshot;
        session.Gateway.Telemetry += writer.OnTelemetry;
        session.AttachProjection(writer);
        writer.Start();
    }

    private void HookAutoRegister(KernelSession session, string modelId, HashSet<int> known)
    {
        var pending = new ConcurrentDictionary<int, byte>();
        foreach (var rms in known) pending[rms] = 1;
        session.Gateway.PositionChanged += e =>
        {
            if (!e.Confirmed || !session.Link.DeviceNos.ContainsKey(e.RmsId) || !pending.TryAdd(e.RmsId, 1)) return;
            session.Runtime.RegisterVehicleAsync(e.RmsId, modelId, e.Pose).ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    pending.TryRemove(e.RmsId, out _);
                    logger.LogWarning(DomainParameter.LogEventId, t.Exception?.GetBaseException(), "自动登记车 {Rms} 失败，下一条位置重试。", e.RmsId);
                }
                else
                {
                    session.Gateway.Reannounce(e.RmsId);
                    Interlocked.Increment(ref session._autoRegistered);
                    logger.LogInformation(DomainParameter.LogEventId, "自动登记车 {Rms}：{Code}（全局格 {Cell}）。",
                        e.RmsId, session.Publication.Codes.CodeOf(e.Pose.CellIdx) ?? "?", e.Pose.CellIdx);
                }
            }, TaskScheduler.Default);
        };
    }
}
