using Kean.Domain.Kernel.Enums;
namespace Kean.Domain.Kernel.Runtime;


// 重启重建入口（重建过程与恢复期结束判定见 RecoveryService）、拍号换算。
// 原则只有一条——"扩大或保持占用"的输入先同步落库再生效，"缩小占用"的输入可异步；
// 这样库里的每一项要么准确、要么偏大，重建出来的占用 ⊇ 崩溃前的真实占用（宁可多占，不能少占）。
public sealed partial class SiteRuntime {

    /// <summary>拍号 → UTC（对外）：派车执行器的拍号与内核同源，作业库落库计时经它换成 UTC</summary>
    public DateTime UtcOfTick(int tick) => _ticks.TickToUtc(tick);

    /// <summary>UTC → 拍号（对外）：作业库启动加载时把库里的 UTC 计时换回本次进程的拍号（拍号原点每次启动重置）</summary>
    public int TickOfUtc(DateTime utc) => _ticks.TickOfUtc(utc);

    // ==================== 重启重建 ====================

    /// <summary>
    /// 进程重启后由宿主在注册任何车之前调用一次：
    /// ① 从 IKernelStore 加载全部车辆、Route、水位、残余、附加冻结格与未释放的资源账本；
    /// ② 软预约不落库，预约表保持为空；场地转 Recovering，不签发任何许可；
    /// ③ 故障 / 维护车保持原状态等人工，其余车一律进"定位中"，占用冻结为库里的范围（ConfirmedStep 偏旧只会偏大）；
    /// ④ 之后每台车的第一条 Confirmed 走 HandleLocating 判自洽；全部有结论或超时后由 Pump 转 Running（TryFinishRecovery）。
    /// </summary>
    public Task RecoverAsync() => RunAsync(RecoverGuardedAsync, null, "Recover");

    // 恢复失败的场地处于"半重建"状态，此标志为真时拒绝除 Recover 以外的全部写入、许可问询一律回 NotReady（fail-closed），只能修正后重新 Recover
    private volatile bool _recoveryFailed;

    /// <summary>
    /// 带失败保护的重启重建：RecoverCoreAsync 中途抛异常（如库里有未注册车型）时，清空已半重建的内存（不留半套占用参与判定），
    /// 置 fail-closed 标志并发 Critical 告警，异常照常抛给宿主；修正配置后再次调用 Recover 成功即自动解除
    /// </summary>
    private async Task RecoverGuardedAsync() {
        try {
            await _recovery.RecoverCoreAsync(WriterInstanceId).ConfigureAwait(false);
            _recoveryFailed = false;
        } catch (Exception ex) {
            _recoveryFailed = true;
            _vehicles.Clear(); _table.Clear(); _ledger.Clear(); _jams.Clear();
            Raise(AlarmLevel.Critical, AlarmKind.InvariantViolated, null, $"重启重建失败，内核已 fail-closed（拒绝写入与许可，需修正后重新 Recover）：{ex.Message}");
            throw;
        }
    }

}
