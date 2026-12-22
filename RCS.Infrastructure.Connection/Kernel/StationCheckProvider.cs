using Kean.Domain.Device.Checks;
using Kean.Domain.Device.Models;
using Kean.Domain.Device.Repositories;
using Kean.Domain.Kernel;
using Kean.Domain.Kernel.Runtime;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Infrastructure.Connection.Kernel
{
    /// <summary>
    /// 站台取放货检测（实现内核的 IStationCheckPort）：任务所在的路由边填了 ROUTE_CHECK 用它的，没填用 Kernel:Port 的规则补上站台号，
    /// 再交给 SendCheck 现读设备。ROUTE_CHECK 每次都读库，改完立即生效。读不到、超时、规则写错都算不满足。
    /// </summary>
    public sealed class StationCheckProvider(IServiceScopeFactory scopes, KernelOptions options) : IStationCheckPort
    {
        public const string NoStation = "?";
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(3);
        private readonly ConcurrentDictionary<string, string> _stations = new();   // 格码 → 站台设备号（WCS_CELL.cell_code_wms），运行中不变
        private readonly ConcurrentDictionary<long, int> _routes = new();          // 任务号 → 路由边，建单后不变

        public async Task<IReadOnlyDictionary<StationCheckRequest, StationResult>> CheckAsync(IReadOnlyList<StationCheckRequest> items)
        {
            var rules = await RulesOf(items);
            var states = (await Task.WhenAll(rules.Values.Distinct().Select(async rule => (rule, state: await Judge(rule))))).ToDictionary(x => x.rule, x => x.state);
            return rules.ToDictionary(x => x.Key, x => states[x.Value]);
        }

        /// <summary>
        /// 每一项要查的表达式（空串 = 不查；NoStation = 站台格没填设备号，查不了）
        /// </summary>
        private async Task<Dictionary<StationCheckRequest, string>> RulesOf(IReadOnlyList<StationCheckRequest> items)
        {
            using var scope = scopes.CreateScope();
            var instructions = scope.ServiceProvider.GetRequiredService<IInstructionRepository>();
            var devices = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
            var cells = scope.ServiceProvider.GetRequiredService<ICellCommonRepository>();
            foreach (var gone in _routes.Keys.Except(items.Select(x => x.TaskNo)).ToList()) _routes.TryRemove(gone, out _);   // 指令号到 30000 会从头用，结束的单不留
            var custom = new Dictionary<int, string>();
            // 站台到站台的边只有一条 ROUTE_CHECK，算放货的
            var drops = items.Where(x => x.Drop).Select(x => x.TaskNo).ToHashSet();
            var rules = new Dictionary<StationCheckRequest, string>();
            foreach (var item in items)
            {
                if (!_routes.TryGetValue(item.TaskNo, out var route))
                {
                    _routes[item.TaskNo] = route = (await instructions.GetInstruction((nameof(Instruction.Number), Convert.ToInt32(item.TaskNo))))?.Route ?? 0;
                }
                if (!custom.TryGetValue(route, out var check))
                {
                    custom[route] = check = route > 0 ? (await devices.GetRoute(route))?.Check?.Trim() : null;
                }
                if (!string.IsNullOrEmpty(check) && (item.Drop || !drops.Contains(item.TaskNo)))
                {
                    rules[item] = check;
                    continue;
                }
                if (!_stations.TryGetValue(item.CellCode, out var station) && (await cells.GetCellFromZXY(item.CellCode))?.cell_code_wms?.Trim() is { Length: > 0 } wms)
                {
                    _stations[item.CellCode] = station = wms;   // 没填的不缓存，补上后立即生效
                }
                rules[item] = RuleOf(item.Drop ? options.Port.DropCheck : options.Port.PickCheck, station);
            }
            return rules;
        }

        /// <summary>
        /// 默认规则补上站台号；没配规则不查，配了规则但站台格没有设备号返回 NoStation
        /// </summary>
        public static string RuleOf(string rule, string station) =>
            string.IsNullOrWhiteSpace(rule) ? string.Empty : string.IsNullOrEmpty(station) ? NoStation : SendCheckRules.ForStation(rule, station);

        private async Task<StationResult> Judge(string rule)
        {
            if (rule == NoStation)
            {
                return new StationResult(StationState.Unreadable, "WCS_CELL 里这个站台格没填 cell_code_wms（设备号），不知道查哪台设备");
            }
            if (string.IsNullOrWhiteSpace(rule))
            {
                return new StationResult(StationState.Ready);
            }
            try
            {
                var failed = await Read(rule).WaitAsync(ReadTimeout);
                return new StationResult(StateOf(failed), string.Join("；", failed.Select(f => f.Text)));
            }
            catch (Exception ex)
            {
                return new StationResult(StationState.Unreadable, $"{rule}：{(ex is TimeoutException ? "读设备超时" : ex.GetBaseException().Message)}");
            }
        }

        private async Task<List<SendCheck.Failure>> Read(string rule)
        {
            await using var scope = scopes.CreateAsyncScope();   // 各站台同时读，每个用自己的作用域
            return await new SendCheck(scope.ServiceProvider).Check(rule, strict: true);
        }

        /// <summary>
        /// 不满足的项归成一个原因
        /// </summary>
        public static StationState StateOf(IReadOnlyList<SendCheck.Failure> failed) =>
            failed.Count == 0 ? StationState.Ready
            : failed.Any(f => f.Unreadable || f.Term == null) ? StationState.Unreadable
            : failed.Any(f => f.Term is { Kind: 'D', Not: true }) ? StationState.Goods
            : failed.Any(f => f.Term is { Kind: 'D', Not: false, Bit: null }) ? StationState.Empty
            : failed.All(f => f.Term is { Kind: 'L', Not: true }) ? StationState.Logic
            : StationState.Busy;
    }
}
