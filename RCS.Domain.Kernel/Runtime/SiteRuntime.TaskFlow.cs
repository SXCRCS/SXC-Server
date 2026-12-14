using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.TaskFlow;
using System.Globalization;

namespace Kean.Domain.Kernel.Runtime;

public sealed partial class SiteRuntime
{
    // 只在循环上拷贝当前/最近结束的指定车请求，不扫描无界账本，不调写入路径的清扫、推送或恢复逻辑。
    internal Task<ManualSnapshot> ReadManualSnapshotAsync(CancellationToken stop)
    {
        var result = new TaskCompletionSource<ManualSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Reject() => result.TrySetException(new ObjectDisposedException(nameof(SiteRuntime)));
        Task Capture()
        {
            try
            {
                stop.ThrowIfCancellationRequested();
                var site = BuildSnapshot();
                var rows = new List<ManualRow>();
                foreach (var v in site.Vehicles)
                {
                    foreach (var id in new[] { v.RequestId, v.LastEndedRequestId }.Distinct())
                    {
                        if (id == null || _requests.LedgerOf(id) is not { } m || m.RmsId != v.RmsId ||
                            m.JobId != null || m.ClaimVersion != null || m.Admission.Authority != MoveAuthority.Manual ||
                            (m.State == MoveRequestState.Admitted) != (id == v.RequestId)) continue;
                        var prefix = "MAN-" + m.RmsId.ToString(CultureInfo.InvariantCulture) + "-";
                        if (m.RmsId <= 0 || !id.StartsWith(prefix, StringComparison.Ordinal) ||
                            !Guid.TryParseExact(id.AsSpan(prefix.Length), "N", out var guid) || id != prefix + guid.ToString("N")) continue;
                        var wait = _vehicles.TryGetValue(m.RmsId, out var car) && car.Pending?.Job.RequestId == id
                            ? car.Pending.LastReason.ToString() : null;
                        rows.Add(new(m, RecoveryOption.Deny("任务流仅供查看，不能从此入口恢复请求"), wait));
                    }
                }
                result.TrySetResult(new(site, rows.ToArray(), _map.TickMs));
            }
            catch (Exception e) { result.TrySetException(e); }
            return Task.CompletedTask;
        }
        if (!_channel.Writer.TryWrite(new KernelMessage(KernelMessageKind.Query, "ReadManualSnapshot",
                null, Capture, () => { }, Reject))) Reject();
        return result.Task;
    }
}
