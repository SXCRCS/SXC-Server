using Kean.Domain.Kernel.Commands;
using Kean.Domain.Kernel.Vehicles;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;

namespace Kean.Domain.Kernel.CommandHandlers
{
    /// <summary>
    /// shk：启动内核命令处理程序：组装一次运行会话并挂到 KernelHost【迁移方案§2.3.12 E-1】
    /// shk：组装顺序（每步依赖前一步，顺序不可调）：
    /// shk：① 按 Kernel:Map 发布 / 沿用地图 → ② 存储绑定地图几何（库里存 (层, 本层格号)）→ ③ 生产配置（宿主异步、必须落库）→
    /// shk：④ 建车辆链路（不打开）→ ⑤ 编解码（码板坐标 seer 按格码换全局格）→ ⑥ 网关（Shadow 由模式决定）+ 登记链路里的车 →
    /// shk：⑦ 内核（Store + 审计）→ 许可端口 → ⑧ 内核恢复（含取写权，令牌加一）→ 网关对账活动设备任务 → ⑨ 自动登记新车 → ⑩ 打开链路 → ⑪ 挂载。
    /// shk：任一步失败：已建对象逆序回收、不挂载、原因写进命令输出并记日志；旧系统不受影响（fail-closed）
    /// </summary>
    public sealed class StartKernelCommandHandler(
        ILogger<StartKernelCommandHandler> logger,   // 日志
        KernelHost host,                             // 内核持有者（单例）
        KernelOptions options,                       // Kernel 配置
        ISiteMapService maps,                        // 地图发布 / 加载
        IScopeFactory<Services.KernelSessionStores> storeScopes,  // 会话存储（内核真源、设备任务台账、作业库；每次启动一个作用域）
        IKernelAuditSink audit,                      // 审计 / 告警外发
        IVehicleLinkProvider links,                  // 车辆链路提供者（Domain.Device 实现）
        IVehicleModelProvider vehicleModels,         // 车型提供者：车型适配 + 帧编解码（Domain.Device 实现，2026-12-09 迁出内核）
        ILiftPortProvider liftPorts,                 // shk：提升机乘梯端口提供者（Domain.Device 实现，复用原提升机驱动与 OPC UA 连接）【TCP车辆链路补齐方案 L3】
        IBusinessTaskPort business,                  // shk：业务桥接端口（Active 的业务桥接用，rms_tasks / 货位 / IO_CONTROL / T_DEVICE_TASK）【迁移方案§2.3.12 E-3】
        IKernelProjectionSink projection             // shk：投影输出（rms_vehicles / 锁格 / vehicle_occupancy / 推前端）【迁移方案§2.3.12 E-4】
    ) : CommandHandler<StartKernelCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(StartKernelCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult is { IsValid: false } vr)
            {
                Output(nameof(command.Reason), string.Join("；", vr.Errors.Select(e => e.ErrorMessage)));
                return;
            }
            var mode = command.Mode ?? options.Mode;
            // shk：启停串行：先取 KernelHost 的启停闸，再查是否已在运行。作用逻辑：组装里会取写权（库里令牌加一），两次并发启动若都去取，
            // shk：后取的一方会把先挂载那一方的令牌顶掉、让它被围栏拒写；串行后第二次启动取到闸时已能看到挂载的会话，直接幂等返回，只有一个会取写权【TCP车辆链路补齐方案 T7】
            await host.LifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // shk：已在运行：幂等返回（宿主重试 / 人工重复启动都不建第二个写者）
                if (host.Session != null)
                {
                    Output(nameof(command.Started), true);
                    Output(nameof(command.Reason), "内核已在运行");
                    return;
                }
                if (mode == KernelMode.Off)
                {
                    Output(nameof(command.Reason), "Kernel:Mode = Off，不启动内核");
                    return;
                }

                var cleanup = new Stack<Func<ValueTask>>();
                try
                {
                    var session = await BuildAsync(mode, command.Operator, cleanup, cancellationToken).ConfigureAwait(false);
                    if (!host.Attach(session))
                    {
                        // shk：兜底：有调用绕过启停闸抢先挂载时，本次建的会话整体回收
                        await session.DisposeAsync().ConfigureAwait(false);
                        Output(nameof(command.Reason), "内核已在运行");
                    }
                    else
                    {
                        logger.LogInformation(DomainParameter.LogEventId, "内核已启动：场地 {Site}，模式 {Mode}，地图版本 {Build}，链路车数 {Count}。",
                            options.SiteId, mode, session.Publication.BuildId, session.Link.DeviceNos.Count);
                    }
                    Output(nameof(command.Started), true);
                }
                catch (Exception ex)
                {
                    // shk：逆序回收已建对象（链路、网关、内核），每步单独容错
                    while (cleanup.Count > 0)
                    {
                        try { await cleanup.Pop()().ConfigureAwait(false); }
                        catch (Exception e) { logger.LogWarning(DomainParameter.LogEventId, e, "内核启动失败后的回收出错。"); }
                    }
                    logger.LogError(DomainParameter.LogEventId, ex, "内核启动失败（场地 {Site}，模式 {Mode}），本次不挂载，旧系统不受影响。", options.SiteId, mode);
                    Output(nameof(command.Reason), $"内核启动失败：{ex.GetBaseException().Message}");
                }
            }
            finally
            {
                host.LifecycleGate.Release();
            }
        }

        /// <summary>
        /// shk：按序组装一次会话；每建好一个需要回收的对象就压入 cleanup，失败时由调用方逆序回收【迁移方案§2.3.12 E-1】
        /// </summary>
        private async Task<KernelSession> BuildAsync(KernelMode mode, string op, Stack<Func<ValueTask>> cleanup, CancellationToken ct)
        {
            // shk：① 发布 / 沿用地图（内容没变沿用原 build_id）；告警只记日志
            var pub = await maps.PublishAsync(options.Map, op).ConfigureAwait(false);
            foreach (var w in pub.Warnings) logger.LogWarning(DomainParameter.LogEventId, "地图发布告警：{Warning}", w);

            // shk：③ 生产配置：宿主异步模式（单写者线程不等外部）、必须注入存储、设备 / 落库限时取 Kernel 配置
            var map = pub.Map with { Config = KernelConfig.ForProduction(pub.Map.Config, options.DevicePortTimeoutMs, options.StoreTimeoutMs) };

            // shk：② 存储绑定地图几何与版本（内核恢复读库前必须绑定）。本会话开一个作用域取自己的一套存储——
            // shk：写权令牌、地图、拍号换算、作业缓存都只属于本会话，内核重启后旧会话迟到的写按旧令牌被围栏拒绝，不借用新会话的绑定【TCP车辆链路补齐方案 T7】
            var storeScope = storeScopes.Create();
            cleanup.Push(() => { storeScope.Dispose(); return ValueTask.CompletedTask; });
            var stores = storeScope.Service;
            stores.Bind(map, pub.BuildId, pub.ConfigVersion);

            // shk：④ 车辆链路（只建不开）；关闭方法先入栈，后面任一步失败都能断开
            var link = await links.CreateAsync(ct).ConfigureAwait(false);
            cleanup.Push(async () => await link.CloseAsync().ConfigureAwait(false));

            // shk：⑤ 编解码：由车型提供者按链路给出的车载设备号建（配置里没写设备号的车按链路补齐，E-Q5）；seer 键是格码，换成全局格，地图上没有的格码忽略
            var seerByCode = await maps.LoadSeerAsync().ConfigureAwait(false);
            var seer = new Dictionary<int, CellSeer>();
            int seerMissing = 0;
            foreach (var (code, v) in seerByCode)
            {
                if (pub.Codes.TryGetCell(code, out int cell)) seer[cell] = v; else seerMissing++;
            }
            if (seerMissing > 0) logger.LogWarning(DomainParameter.LogEventId, "WCS_CELL 有 {Count} 个格码不在已发布地图上，其实测坐标忽略。", seerMissing);
            var codec = vehicleModels.CreateCodec(map, link.DeviceNos, seer);

            // shk：⑥ 网关：参数复制一份，Shadow 只由模式决定（不读配置里的 Shadow，防止 Active 被误配成不下发）
            var g = options.Gateway;
            var gwOptions = new VehicleGatewayOptions
            {
                AckTimeoutMs = g.AckTimeoutMs, MaxResend = g.MaxResend, OfflineMs = g.OfflineMs, SettleFrames = g.SettleFrames,
                StopEvidenceTimeoutMs = g.StopEvidenceTimeoutMs, PermitRetryMs = g.PermitRetryMs, TelemetryPeriodMs = g.TelemetryPeriodMs,
                MaxSegmentCells = g.MaxSegmentCells, TimerMs = g.TimerMs, Shadow = mode == KernelMode.Shadow,
                MailboxWarnDepth = g.MailboxWarnDepth, NoProgressMs = g.NoProgressMs,
                LiftEntryTimeoutMs = g.LiftEntryTimeoutMs, LiftRideTimeoutMs = g.LiftRideTimeoutMs,
            };
            var model = vehicleModels.CreateAdapter();   // shk：车型耗时先用默认值，待现场标定（§2.3.9 C-6）
            var clock = new MonotonicClock();
            // shk：提升机乘梯端口（L3）：按 Kernel:Map:Lifts 建；没配或一台都接不上 = null（换层段报 LiftUnavailable，派车不允许跨层）
            var lift = await liftPorts.CreateAsync(options.Map.Lifts, ct).ConfigureAwait(false);
            if (lift == null && options.Map.Lifts.Count > 0)
                logger.LogWarning(DomainParameter.LogEventId, "配置了 {Count} 台提升机，但一台都没接上（检查 Kernel:Map:Lifts 的 DeviceId 与 WCS_DEVICE），本次不允许换层。", options.Map.Lifts.Count);
            var gateway = new TcpVehicleGateway(map, model, codec, link.Link, stores.DeviceTasks, clock, gwOptions, lift: lift,
                log: s => logger.LogInformation(DomainParameter.LogEventId, "车辆网关：{Message}", s));
            cleanup.Push(async () => await gateway.DisposeAsync().ConfigureAwait(false));
            foreach (var rms in link.DeviceNos.Keys) gateway.AddVehicle(rms);

            // shk：⑦ 内核：网关既是下发端口也是上报端口；审计 / 告警外发到 kernel_audit、vehicle_alarm
            var runtime = new SiteRuntime(map, new IVehicleAdapter[] { model }, gateway, gateway, clock, stores.Store, auditSink: audit);
            cleanup.Push(() => { runtime.Dispose(); return ValueTask.CompletedTask; });
            gateway.AttachPermitPort(runtime.PermitPort);

            // shk：⑧ 恢复：内核先取写权（令牌加一，旧实例迟到写一律被拒）并从库重建；网关再取回活动设备任务等第一帧对账
            await runtime.RecoverAsync().ConfigureAwait(false);
            var loadedCodes = await maps.LoadLoadedCellsAsync().ConfigureAwait(false);
            var loadedCells = new List<int>(loadedCodes.Count);
            foreach (var code in loadedCodes)
                if (pub.Codes.TryGetCell(code, out int cellIdx)) loadedCells.Add(cellIdx);
            await runtime.SetInitialGoodsStateAsync(loadedCells).ConfigureAwait(false);
            logger.LogInformation(DomainParameter.LogEventId, "内核货位有货态初始化完成：同步有货格 {Count} 个（源库命中 {Total} 个）。", loadedCells.Count, loadedCodes.Count);
            int adopted = await gateway.RecoverAsync().ConfigureAwait(false);
            var known = runtime.Query().Vehicles.Select(v => v.RmsId).ToHashSet();
            logger.LogInformation(DomainParameter.LogEventId, "内核恢复完成：库里车辆 {Vehicles} 台，取回活动设备任务 {Tasks} 条。", known.Count, adopted);
            foreach (var rms in known.Where(r => !link.DeviceNos.ContainsKey(r)))
                logger.LogWarning(DomainParameter.LogEventId, "库里的车 {Rms} 不在当前链路配置里（WCS_DEVICE 未配或已删除），它不会再有上报。", rms);

            var session = new KernelSession(mode, pub, runtime, gateway, link, clock, storeScope,
                log: s => logger.LogWarning(DomainParameter.LogEventId, "{Message}", s));

            // shk：Active：组装派车执行器（作业库、快照、移动网关、派车 / 充电策略）；Shadow 不建，只观察【迁移方案§2.3.12 E-3】
            if (mode == KernelMode.Active) await BuildDispatchAsync(session, map, model, clock, gateway, stores.Jobs).ConfigureAwait(false);

            // shk：投影：订阅快照推送与遥测，独立循环合并写旧表（Shadow 只写 rms_vehicles）【迁移方案§2.3.12 E-4】
            if (options.Projection.Enabled) AttachProjection(session);

            // shk：⑨ 自动登记：库里没有、链路里有的车，收到第一条有效位置时按车自报的格登记（之后的帧照常上线、判自洽）
            if (options.AutoRegisterVehicles) HookAutoRegister(session, model.ModelId, known);

            // shk：⑩ 打开链路（生产：只确认原程序连接在监听，上行由 AutoReceiveTcpCommandHandler 在会话挂到 KernelHost 后经网关 PostStatus 投入；会话挂上前的帧丢弃，下一帧即上线）
            await link.OpenAsync().ConfigureAwait(false);
            return session;
        }

        /// <summary>
        /// shk：Active 的派车侧组装【迁移方案§2.3.12 E-3】：
        /// shk：① 作业库绑定拍号换算（取自本次内核实例，拍号原点每次启动重置）并从库加载未结束作业与未消费出箱；
        /// shk：② 电量遥测：网关遥测事件 → TelemetryStore（策略按它判电量，带单调序号）；
        /// shk：③ 策略配置：版本 = 地图配置版本；充电按 Kernel:Charging 绑定（触发线取旧字典，充电位 = 地图充电格，用户 2026-12-08 确认 E-3 一并做）；
        /// shk：④ 快照构建器 + 移动网关（请求登记 / 认领关闭 fence 先在内存，落库列为后续项）+ 派车执行器（严格顺序派车、默认充电策略）；
        /// shk：⑤ 业务桥接（rms_tasks ⇄ 作业库，原地取放经网关）挂到会话，由宿主的桥接循环驱动。
        /// shk：执行器首拍会自己先做重启对账（Recover），所以这里不另调
        /// </summary>
        /// <param name="sessionJobs">本会话的作业库实例（拍号换算与缓存只属于本会话）【TCP车辆链路补齐方案 T7】</param>
        private async Task BuildDispatchAsync(KernelSession session, SiteMap map, IVehicleAdapter model, IClock clock, TcpVehicleGateway gateway, IPersistentJobStore sessionJobs)
        {
            var runtime = session.Runtime;
            sessionJobs.BindClock(runtime.UtcOfTick, runtime.TickOfUtc);
            int loaded = sessionJobs.Load();
            var telemetry = new TelemetryStore();
            long seq = 0;
            gateway.Telemetry += e => telemetry.Report(e.RmsId, e.BatteryPercent, clock.UtcNow, Interlocked.Increment(ref seq));
            // shk：充电配置与充电位（地图上的充电格，桩名 = 格码）【迁移方案§2.3.12 E-3】
            var baseCfg = StrategyConfig.Default(Math.Max(1, session.Publication.ConfigVersion));
            var charging = await ChargingConfigAsync(baseCfg.Charging).ConfigureAwait(false);
            // shk：L5：换层开关不单独配置——提升机乘梯端口接上了就允许跨层派车 / 充电，接不上就不允许（与 LiftUnavailable 一致）【TCP车辆链路补齐方案 L5】
            // shk：【TCP车辆链路补齐方案 L6】层均衡不单独设开关：与换层开关一致；参数读旧字典，自由避让点解析成各层停车格
            var layer = await LayerConfigAsync(baseCfg.Layer with { AllowChangeLayer = gateway.Lift != null, LayerRebalanceEnabled = gateway.Lift != null },
                map, session.Publication.Codes).ConfigureAwait(false);
            var cfg = (baseCfg with { Charging = charging, Layer = layer }).Validate();
            var chargers = ChargersOf(map, session.Publication.Codes);
            if (charging.Enabled && chargers.Count == 0)
                logger.LogWarning(DomainParameter.LogEventId, "内核充电已启用，但地图上没有充电格（Kernel:Map:ChargerDicts 未配或字典为空），车不会被派去充电。");
            var builder = new StrategySnapshotBuilder(options.SiteId, runtime, map, () => cfg, sessionJobs, telemetry,
                session.Link.DeviceNos.Keys.Select(r => new VehicleProfile(r)), chargers, () => clock.UtcNow, runtime.UtcOfTick(0));
            var moves = new KernelMoveGateway(runtime, map, () => cfg.Version, builder.GenerationOf);
            var models = new Dictionary<string, IVehicleAdapter> { [model.ModelId] = model };
            var coordinator = new DispatchCoordinator(options.SiteId, cfg, map, models, sessionJobs, moves, builder,
                new StrictOrderDispatchPolicy(cfg), new DefaultChargingPolicy(cfg), () => clock.UtcNow);
            // shk：⑤ 业务桥接：原地取放走网关原地服务；车况取内核快照；告警写日志【迁移方案§2.3.12 E-3】
            var bridge = new Legacy.BusinessBridge(map, session.Publication.Codes, business, sessionJobs, coordinator, moves,
                (rms, kind) => gateway.ServiceAsync(rms, kind), () => runtime.Query().Vehicles, () => session.NowTick, () => clock.UtcNow, options.Bridge,
                info: s => logger.LogInformation(DomainParameter.LogEventId, "业务桥接：{Message}", s),
                warn: s => logger.LogWarning(DomainParameter.LogEventId, "业务桥接：{Message}", s),
                onGoodsChanged: (cell, hasGoods) => runtime.SetGoodsStateAsync(cell, hasGoods));
            session.AttachDispatch(coordinator, sessionJobs, moves, bridge, cfg, chargers);
            logger.LogInformation(DomainParameter.LogEventId, "派车执行器已组装：加载未结束作业 {Jobs} 条（策略配置版本 {Version}，充电 {Charging}，触发 {Low}% / 结束 {Full}%，充电位 {Chargers} 个）。",
                loaded, cfg.Version, cfg.Charging.Enabled ? "开" : "关", cfg.Charging.ChargeThreshold, cfg.Charging.ResumeThreshold, chargers.Count);
            // shk：【TCP车辆链路补齐方案 L6】层均衡启用情况
            if (cfg.Layer.LayerRebalanceEnabled)
                logger.LogInformation(DomainParameter.LogEventId, "层均衡已启用：评估周期 {Period} 秒，防抖 {Debounce} 秒，允许换层电量 {Soc}，允许换层任务数 {Limit}，有避让点的层 {Layers} 个。",
                    cfg.Layer.EvalPeriodSeconds, cfg.Layer.DebounceSeconds, cfg.Layer.AllowChangeLayerSoc?.ToString() ?? "未配", cfg.Layer.AllowChangeLayerTaskLimit?.ToString() ?? "未配",
                    cfg.Layer.FreeParkingCells?.Count ?? 0);
        }

        /// <summary>
        /// shk：按 Kernel:Charging 生成充电配置：触发线未配时读旧字典（默认键"不分配任务的电量"，解析失败或没有按 30），其余取配置（默认按旧行为：满电 95、一桩一车）【迁移方案§2.3.12 E-3】
        /// </summary>
        private async Task<ChargingConfig> ChargingConfigAsync(ChargingConfig baseline)
        {
            var c = options.Charging;
            double threshold = 30;
            if (c.ChargeThreshold is double t) threshold = t;
            else if (!string.IsNullOrWhiteSpace(c.ChargeThresholdDict))
            {
                var dict = await maps.LoadDictAsync(new[] { c.ChargeThresholdDict }).ConfigureAwait(false);
                if (dict.TryGetValue(c.ChargeThresholdDict, out var v) && double.TryParse(v?.Trim(), out var d)) threshold = d;
                else logger.LogWarning(DomainParameter.LogEventId, "旧字典 {Key} 没有有效值，充电触发线按 30%。", c.ChargeThresholdDict);
            }
            return baseline with
            {
                Enabled = c.Enabled, ChargeThreshold = threshold, ResumeThreshold = c.ResumeThreshold, MaxQueueLength = c.MaxQueueLength,
                EffectiveCapacityWh = c.EffectiveCapacityWh, ReserveWh = c.ReserveWh, SafetyFactor = c.SafetyFactor,
                MaxTelemetryAgeSec = c.MaxTelemetryAgeSec, CooldownTicks = c.CooldownTicks,
            };
        }

        /// <summary>
        /// shk：【TCP车辆链路补齐方案 L6】层均衡参数：读旧字典（键名以旧 AutoChangeLayerTaskCommandHandler 为准），解析失败用旧代码缺省并记 Warning；
        /// shk：【TCP车辆链路补齐方案 L6】"允许换层电量" / "允许换层"没有缺省，取不到则留空（层均衡不选车并告警）；
        /// shk：【TCP车辆链路补齐方案 L6】停车格 = 旧字典"X层自由避让点"（X = 一 / 二 / 三…，分号分隔的格码）解析成全局格，只收本层的格；某层没有就不向该层调车
        /// </summary>
        private async Task<LayerConfig> LayerConfigAsync(LayerConfig baseline, SiteMap map, CellCodeIndex codes)
        {
            if (!baseline.LayerRebalanceEnabled) return baseline;
            var layers = map.Layers is { Count: > 0 } ls ? ls.ToList() : new List<int> { map.Layer };
            string? ParkKey(int ly) => ly is >= 1 and <= 10 ? "一二三四五六七八九十"[ly - 1] + "层自由避让点" : null;
            var keys = new List<string>
            {
                "允许换层电量", "允许换层", "MaxVehiclesPerLayerInScarce", "HighLoadThreshold", "LowLoadThreshold", "MaxVehiclesPerLayer",
                "CriticalTaskThreshold", "MinIdleVehiclesOnTaskLayer", "PeakTaskLimit", "reservedVehicleLayer",
            };
            foreach (var ly in layers) if (ParkKey(ly) is { } pk) keys.Add(pk);
            var dict = await maps.LoadDictAsync(keys).ConfigureAwait(false);
            string? Raw(string key) => dict.TryGetValue(key, out var rv) && !string.IsNullOrWhiteSpace(rv) ? rv.Trim() : null;
            int PosInt(string key, int def)
            {
                if (int.TryParse(Raw(key), out var n) && n > 0) return n;
                logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 没有有效值，按缺省 {Default}。", key, def);
                return def;
            }
            double PosDouble(string key, double def)
            {
                if (double.TryParse(Raw(key), out var d) && d > 0) return d;
                logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 没有有效值，按缺省 {Default}。", key, def);
                return def;
            }
            double? soc = null;
            if (double.TryParse(Raw("允许换层电量"), out var socV) && socV >= 0 && socV <= 100) soc = socV;
            else logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 允许换层电量 没有有效值（0~100），层均衡不选车，请先配置。");
            int? limit = null;
            if (int.TryParse(Raw("允许换层"), out var limitV) && limitV >= 0) limit = limitV;
            else logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 允许换层 没有有效值，层均衡不选车，请先配置。");
            var reserved = (Raw("reservedVehicleLayer") ?? "").Split(new[] { ';', ',', '；', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => int.TryParse(x, out var rn) ? rn : 0).Where(x => x > 0).Distinct().ToList();
            if (reserved.Count == 0) logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 reservedVehicleLayer 没有有效值，保留车层按第 1 层。");
            var parking = new Dictionary<int, IReadOnlyList<int>>();
            foreach (var ly in layers)
            {
                if (ParkKey(ly) is not { } key)
                {
                    logger.LogWarning(DomainParameter.LogEventId, "层均衡：第 {Layer} 层没有对应的自由避让点字典名，不向该层调车。", ly);
                    continue;
                }
                var cells = new List<int>();
                int unknown = 0;
                foreach (var code in (Raw(key) ?? "").Split(new[] { ';', ',', '；', '，', '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (codes.TryGetCell(code, out int cell) && map.LayerOf(cell) == ly) { if (!cells.Contains(cell)) cells.Add(cell); }
                    else unknown++;
                }
                if (unknown > 0) logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 有 {Count} 个格码不在第 {Layer} 层地图上，已忽略。", key, unknown, ly);
                if (cells.Count == 0) logger.LogWarning(DomainParameter.LogEventId, "层均衡：旧字典 {Key} 没有可用的格，层均衡不会向第 {Layer} 层调车。", key, ly);
                else parking[ly] = cells;
            }
            return baseline with
            {
                AllowChangeLayerSoc = soc, AllowChangeLayerTaskLimit = limit,
                MaxVehiclesPerLayerInScarce = PosInt("MaxVehiclesPerLayerInScarce", baseline.MaxVehiclesPerLayerInScarce),
                HighLoadThreshold = PosDouble("HighLoadThreshold", baseline.HighLoadThreshold),
                LowLoadThreshold = PosDouble("LowLoadThreshold", baseline.LowLoadThreshold),
                MaxVehiclesPerLayer = PosInt("MaxVehiclesPerLayer", baseline.MaxVehiclesPerLayer),
                CriticalTaskThreshold = PosInt("CriticalTaskThreshold", baseline.CriticalTaskThreshold),
                MinIdleVehiclesOnTaskLayer = PosInt("MinIdleVehiclesOnTaskLayer", baseline.MinIdleVehiclesOnTaskLayer),
                PeakTaskLimit = PosInt("PeakTaskLimit", baseline.PeakTaskLimit),
                ReservedLayers = reserved.Count > 0 ? reserved : null,
                FreeParkingCells = parking,
            };
        }

        /// <summary>shk：地图上的充电格 → 充电位（桩名取格码，没有格码用 CH-全局格号；进桩方向 Cross，与车型规则一致）【迁移方案§2.3.12 E-3】</summary>
        public static IReadOnlyList<ChargerConfig> ChargersOf(SiteMap map, CellCodeIndex codes) =>
            map.Cells.Where(c => c.Type == CellType.Charger)
                .Select(c => new ChargerConfig(codes.CodeOf(c.CellIdx) ?? $"CH-{c.CellIdx}", map.LayerOf(c.CellIdx), c.CellIdx, TravelAxis.Cross))
                .ToList();

        /// <summary>
        /// shk：建投影写入器并接上数据源：快照推送（车况）、网关遥测（电量）、网关执行器视图（车载任务号）、作业库（在桩充电）；启动合并写循环【迁移方案§2.3.12 E-4】
        /// </summary>
        private void AttachProjection(KernelSession session)
        {
            var writer = new Legacy.ProjectionWriter(options.SiteId, session.Publication, session.Mode, projection,
                rms => session.Gateway.View(rms)?.LastTaskNo ?? 0,
                rms => session.Jobs?.All().Any(j => j.Kind == IntentKind.Charging && j.Status == JobStatus.InService && j.ClaimedBy == rms) ?? false,
                options.Projection.PeriodMs,
                warn: s => logger.LogWarning(DomainParameter.LogEventId, "{Message}", s));
            session.Runtime.SnapshotPublished += writer.OnSnapshot;
            session.Gateway.Telemetry += writer.OnTelemetry;
            session.AttachProjection(writer);
            writer.Start();
        }

        /// <summary>
        /// shk：自动登记新车：订阅网关位置事件，只处理"链路里有、内核里没有"的车，每车只登记一次；登记走内核收件箱异步投递，不阻塞网关邮箱线程。
        /// shk：作用逻辑：首次上线不用逐台人工登记；登记失败（如落库失败）放开重试，下一条位置再试【迁移方案§2.3.12 E-1】
        /// </summary>
        private void HookAutoRegister(KernelSession session, string modelId, HashSet<int> known)
        {
            var pending = new ConcurrentDictionary<int, byte>();
            foreach (var rms in known) pending[rms] = 1;   // shk：库里已有的车不再登记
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
                        // shk：登记前那条上线 / 位置已被内核丢弃（未登记车的事件不收），让网关下一帧重发，车才会上线、判自洽
                        session.Gateway.Reannounce(e.RmsId);
                        Interlocked.Increment(ref session._autoRegistered);
                        logger.LogInformation(DomainParameter.LogEventId, "自动登记车 {Rms}：{Code}（全局格 {Cell}）。",
                            e.RmsId, session.Publication.Codes.CodeOf(e.Pose.CellIdx) ?? "?", e.Pose.CellIdx);
                    }
                }, TaskScheduler.Default);
            };
        }
    }
}
