using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.VehicleState.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;

using static Kean.Domain.Kernel.Enums.VehicleLife;

// yzc: 【章节8.3-Shk-车辆状态机】车辆状态机（方案 v0.7E §8.3，E-4 / E-5 / E-10）：两维模型 生命周期 × 在线性，空闲 / 作业中由路线派生。
// yzc: 本文件是车辆状态的唯一写入口（规则本身在纯函数类 VehicleStateRules，这里只做"调规则 + 统一副作用"）：
// yzc:   InitLife  —— 初始化（注册 / 重建），不走迁移表，写库失败抛给宿主；
// yzc:   Transit   —— 生命周期迁移，按 §8.3.2 迁移总表校验 (来源, 目标, 原因)；E-10 R1：表外迁移 = 拒绝 + 严重告警 + 审计（不抛异常打断单写者循环，附录 A #40 可切回抛异常）；
// yzc:   SetOnline —— 在线性变化（可调度的车掉线同时转定位中，同样过迁移表）；
// yzc:   ManualRegisterPosition / ManualExit / ManualEnterMaintenance —— 人工迁移的前置条件（§8.3.5、§8.13），返回 ManualResult；
// yzc:   ScanOfflineTimeout / ScanPendingRegistrations / OnCommandsInvalidated —— E-10 离线超时转维护、两段式人工登记。
// yzc: 统一副作用一处完成（ApplyStateChange）：先写车辆状态写组；E-10 R2：写失败时内存照常迁移、车进 PersistFault 按拍对账（与 E-7 TryPersistSync 同一口径）；
// yzc: 冻结时出待重评估清单、清挂起记录、删除该车全部软预约；解冻时排重规划；规划代次 / 场地变化版本 +1；记进入时刻与原因；发 VehicleStateChanged 审计。
public sealed partial class SiteRuntime {

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】迁移总表查询（转发到纯规则，验收兼容）</summary>
    internal static bool IsLegalTransition(VehicleLife from, VehicleLife to, VehicleStateCause cause) => VehicleStateRules.IsLegal(from, to, cause);

    /// <summary>
    /// yzc: 【章节8.3-Shk-车辆状态机】E-10 验收入口：经单写者门锁直接请求一次生命周期迁移（只给验收构造"表外迁移"用，生产代码不调）。
    /// yzc: 返回是否迁移成功；严格模式（附录 A #40）下表外迁移抛异常
    /// </summary>
    internal Task<bool> TransitForAcceptanceAsync(int rmsId, VehicleLife to, VehicleStateCause cause) =>
        RunAsync(async () => _vehicles.TryGetValue(rmsId, out var v) && await _life.TransitAsync(v, to, cause, "验收注入").ConfigureAwait(false),
                 name: "TransitForAcceptance");

    /// <summary>yzc: 【章节8.3-Shk-车辆状态机】只读查询：某路线在预约表里是否还有窗口（验收核对"冻结 ⇒ 无窗口"用，经单写者门锁读）</summary>
    internal Task<bool> HasReservationsAsync(string routeId) => RunAsync(() => Task.FromResult(_table.HasRoute(routeId)), name: "HasReservations");

    // ==================== 人工迁移（§8.3.5、§8.13）====================

    // yzc: 【章节8.1-Shk-资源类型】ReleaseAllLeases 在 SiteRuntime.Resources.cs（按账本"持有车"索引释放全部类别）

}
