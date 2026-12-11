using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.RouteState.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节10-Shk-指令与任务状态机】路线状态机（方案 v0.7E §10，E-11）：八态（已规划 / 已下发 / 执行中 / 收尾中 / 完成 / 失败 / 拒绝 / 已取消）
// yzc: + 收尾意图 + 取消属性。本文件是路线状态的**唯一写入口**（规则本身在纯函数类 RouteStateRules，这里只做"调规则 + 统一副作用"）：
// yzc:   NewRouteState / OnRouteCommitted —— 新路线初始化为已规划（随路线提交写组原子落库，写组成功后才发审计）；
// yzc:   ChangeRouteState —— 非终态迁移（→ 已下发 / 执行中 / 收尾中），过合法边表；
// yzc:   RequestRouteCancel —— 取消属性（人工取消 / 两段式人工登记待确认）：先同步落库，再对外发取消；
// yzc:   FinishRoute —— 进终态（原 EndRoute：§8.4 收回 + 结束写组 + 审计 + 业务完成判定）；
// yzc:   AuditRouteSuperseded —— 覆盖式重发的旧路线 → 失败（只发审计）。
// yzc: 统一副作用：进收尾中 / 请求取消 = 停止签发、删已许可步之后的软预约、"等停稳证据"计时起点、停止同号重发、同步落库；
// yzc: 进终态 = §8.4 收回 + 结束写组（位置组带终态记录 → 删路线 → 清待发命令）；所有迁移发 RouteStateChanged（对外的指令进度事件）。
// yzc: 表外迁移 = 拒绝 + Critical + RouteStateRejected 审计，状态与占用不变（附录 A #40 严格模式抛异常）。
public sealed partial class SiteRuntime {

    /// <summary>
    /// yzc: 【章节10-Shk-指令与任务状态机】验收入口：经单写者门锁对当前路线请求一次非终态迁移（只给验收构造"表外迁移"用，生产代码不调）。返回是否迁移成功
    /// </summary>
    internal Task<bool> ChangeRouteStateForAcceptanceAsync(int rmsId, RouteStatus to, RouteStateCause cause) =>
        RunAsync(async () => _vehicles.TryGetValue(rmsId, out var v) && v.Route != null && await _routes.ChangeRouteStateAsync(v, to, cause, "验收注入").ConfigureAwait(false),
                 name: "ChangeRouteStateForAcceptance");
}
