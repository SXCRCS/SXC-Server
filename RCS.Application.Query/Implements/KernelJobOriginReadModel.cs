using Kean.Infrastructure.Database.Repository.Default;
using Kean.Infrastructure.Database.Repository.Default.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Query.Implements
{
    /// <summary>
    /// 作业 → 所属业务控制单与托盘条码。进行中的作业取 rms_tasks（BusinessBridge 入池时回写 job_id）；
    /// rms_tasks 完成后会被清理，此时回退到留痕表 business_flow_segment / business_flow_trace。
    /// </summary>
    internal sealed class KernelJobOriginReadModel(IDefaultDb database)
    {
        internal sealed record Origin(string JobId, long ControlId, string Barcode, int Archived);

        internal async Task<IReadOnlyDictionary<string, Origin>> ReadAsync(IEnumerable<string> jobIds)
        {
            var ids = jobIds.Where(x => x != null).Distinct().ToList();
            var tasks = await QueryHelper.SelectIn(ids, part => database.From<rms_tasks>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(t => part.Contains(t.job_id) && t.Relative_task_no > 0).Select());
            var segments = await QueryHelper.SelectIn(ids, part => database.From<business_flow_segment>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(s => part.Contains(s.job_id)).Select());
            var traces = (await QueryHelper.SelectIn(segments.Select(s => s.control_id), part => database.From<business_flow_trace>().Lock(Infrastructure.Database.Lock.NoLock)
                .Where(t => part.Contains(t.control_id)).Select())).ToDictionary(t => t.control_id);
            return tasks.Select(t => new Origin(t.job_id, t.Relative_task_no, t.pallet_barcode, 0))
                .Concat(segments.Select(s => new Origin(s.job_id, s.control_id, traces.GetValueOrDefault(s.control_id)?.barcode, 1)))
                .GroupBy(x => x.JobId)
                .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Archived).First());
        }
    }
}
