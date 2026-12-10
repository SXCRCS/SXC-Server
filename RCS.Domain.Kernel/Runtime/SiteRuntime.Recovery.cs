using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
// shk：迁自 kernel-demo Scheduling.Kernel/SiteRuntime.Recovery.cs（693e0a4），命名空间改为 Kean.Domain.Kernel.Runtime，正文未改；内核各子命名空间由 GlobalUsings.cs 统一引入【迁移方案§2.3.3】
namespace Kean.Domain.Kernel.Runtime;


// yzc: v0.7A 重启重建（方案 §8.5A、§8.9）：落库辅助 + Recover 入口 + 恢复期结束判定。
// yzc: 原则只有一条——"扩大或保持占用"的输入先同步落库再生效，"缩小占用"的输入可异步；
// yzc: 这样库里的每一项要么准确、要么偏大，重建出来的占用 ⊇ 崩溃前的真实占用（宁可多占，不能少占）。
public sealed partial class SiteRuntime {

    // ==================== 落库辅助 ====================

    // 2026-12-10 解环第 2 步：SaveProgress / BuildSnapshot(v) / SaveVehicleTask / OnOpPersisted / SaveExtraCells 移到 KernelIo，TickToUtc 移到 SiteTicks

    /// <summary>shk：拍号 → UTC（对外）：派车执行器的拍号与内核同源，作业库落库计时经它换成 UTC【迁移方案§2.3.12 E-2】</summary>
    public DateTime UtcOfTick(int tick) => _ticks.TickToUtc(tick);

    /// <summary>shk：UTC → 拍号（对外）：作业库启动加载时把库里的 UTC 计时换回本次进程的拍号（拍号原点每次启动重置）【迁移方案§2.3.12 E-2】</summary>
    public int TickOfUtc(DateTime utc) => _ticks.TickOfUtc(utc);

    // ==================== 重启重建 ====================

    /// <summary>
    /// yzc: 进程重启后由宿主在注册任何车之前调用一次（方案 §8.9）：
    /// yzc: ① 从 IKernelStore 加载全部车辆、Route、水位、残余、附加冻结格与未释放的资源账本；
    /// yzc: ② 软预约不落库，预约表保持为空；场地转 Recovering，不签发任何许可；
    /// yzc: ③ 故障 / 维护车保持原状态等人工，其余车一律进"定位中"，占用冻结为库里的范围（ConfirmedStep 偏旧只会偏大）；
    /// yzc: ④ 之后每台车的第一条 Confirmed 走 HandleLocating 判自洽；全部有结论或超时后由 Pump 转 Running（TryFinishRecovery）。
    /// </summary>
    public void Recover() => Run(RecoverGuarded);

    /// <summary>yzc: 【章节13-编排层】重启重建的异步形式（投递进单写者收件箱，不阻塞调用线程）</summary>
    public Task RecoverAsync() => RunAsync<object?>(() => { RecoverGuarded(); return null; }, null, nameof(Recover));

    // shk：恢复失败的场地处于"半重建"状态，此标志为真时拒绝除 Recover 以外的全部写入、许可问询一律回 NotReady（fail-closed），只能修正后重新 Recover【迁移方案§5-C-9】
    private volatile bool _recoveryFailed;

    /// <summary>
    /// shk：带失败保护的重启重建：RecoverCore 中途抛异常（如库里有未注册车型）时，清空已半重建的内存（不留半套占用参与判定），
    /// shk：置 fail-closed 标志并发 Critical 告警，异常照常抛给宿主；修正配置后再次调用 Recover 成功即自动解除【迁移方案§5-C-9】
    /// </summary>
    private void RecoverGuarded() {
        try {
            _recovery.RecoverCore(WriterInstanceId);
            _recoveryFailed = false;
        } catch (Exception ex) {
            _recoveryFailed = true;
            _vehicles.Clear(); _table.Clear(); _ledger.Clear(); _liveness.LastEdges.Clear(); _cycleRegistry.Clear();
            Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null, $"重启重建失败，内核已 fail-closed（拒绝写入与许可，需修正后重新 Recover）：{ex.Message}");
            throw;
        }
    }

}
