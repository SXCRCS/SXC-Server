using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.RequestLife.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: 【章节12-Shk-策略模块】E-13 业务请求生命周期唯一出口（设计方案 v0.7E §10.6 / §12.5）。
// yzc: 请求挂在三个执行槽上：活跃路线 Route.Job、排队 Pending、退让续程 Continuation；进展记账 ReqProgress 只是记账，不算执行槽。
// yzc: · 各写入点只"声明"结局（DeclareEnd：完成 / 失败 / 拒绝 / 已取消 / 不可达 / 被覆盖），不直接发事件；
// yzc: · 每次内核操作收尾（Run / 事件处理之后）由 SweepRequests 统一比对：上次持有、本次已不在任何执行槽的请求 → EndRequest（唯一出口）：
// yzc:   清记账、记墓碑、发 RequestEnded；没有声明的按 Dropped 出口并发 Critical（实现缺陷，以后新增写入点漏声明也不会静默）；
// yzc: · 同一次操作里先离开又回到槽里（失败后自动重排、续程接上）不算结束，声明随操作收尾丢弃。
public sealed partial class SiteRuntime {

    /// <summary>yzc: 【章节12-Shk-策略模块】门锁内每次操作（写入口 / 上行事件 / 许可问询）的收尾：先处理收件箱，再做请求清扫（已关闭实例不做）</summary>
    private void FinishOperation() {
        DrainInbox();
        if (!_disposed) _requests.SweepRequests();
    }

    /// <summary>yzc: 【章节12-Shk-策略模块】验收入口：不声明结局直接清掉排队槽（模拟"新增写入点漏声明"），检验兜底清扫按 Dropped 出口</summary>
    internal void DropPendingSilentlyForAcceptance(int rmsId) => Run(() => {
        if (_vehicles.TryGetValue(rmsId, out var v) && v.Pending != null) _requests.SetPending(v, null);
    });
}
