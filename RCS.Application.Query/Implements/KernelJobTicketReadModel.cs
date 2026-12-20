using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 作业 → 四向车工单（rms_tasks.job_id，BusinessBridge 入池时回写）。工单完成后归档到 rms_tasks_his，
    /// 两张表都查，同一作业以执行中的 rms_tasks 为准。LYR- / PRK- / YLD- 等内核自生作业没有工单。
    /// </summary>
    internal sealed class KernelJobTicketReadModel(IDefaultDb database)
    {
        internal sealed record Ticket(long TaskNo, long RelativeTaskNo, string PalletBarcode, int TaskLevel, int TaskKind, int Status, string Remark);

        internal async Task<IReadOnlyDictionary<string, Ticket>> ReadAsync(IEnumerable<string> jobIds)
        {
            var ids = jobIds.Where(x => x != null).Distinct().ToList();
            var tickets = new Dictionary<string, Ticket>();
            if (ids.Count == 0) return tickets;
            foreach (var t in await QueryHelper.SelectIn(ids, part => database.From<rms_tasks_his>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(x => part.Contains(x.job_id)).Select()))
                tickets[t.job_id] = new Ticket(t.Task_no, t.Relative_task_no, t.pallet_barcode, t.task_level, t.task_kind, t.status, t.remark);
            foreach (var t in await QueryHelper.SelectIn(ids, part => database.From<rms_tasks>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(x => part.Contains(x.job_id)).Select()))
                tickets[t.job_id] = new Ticket(t.Task_no, t.Relative_task_no, t.pallet_barcode, t.task_level, t.task_kind, t.status, t.remark);
            return tickets;
        }
    }
}
