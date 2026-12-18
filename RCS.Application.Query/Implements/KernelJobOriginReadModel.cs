using Dapper;
using Kean.Infrastructure.Database.Repository.Default;
using System.Collections.Generic;
using System.Data;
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
        private const string Sql = """
            SELECT t.job_id AS JobId, CAST(t.Relative_task_no AS bigint) AS ControlId, t.pallet_barcode AS Barcode, 0 AS Archived
            FROM dbo.rms_tasks t WHERE t.job_id IN @Ids AND t.Relative_task_no > 0
            UNION ALL
            SELECT s.job_id, s.control_id, ft.barcode, 1
            FROM dbo.business_flow_segment s
            LEFT JOIN dbo.business_flow_trace ft ON ft.control_id = s.control_id
            WHERE s.job_id IN @Ids
            """;

        internal sealed record Origin(string JobId, long ControlId, string Barcode, int Archived);

        internal async Task<IReadOnlyDictionary<string, Origin>> ReadAsync(IEnumerable<string> jobIds)
        {
            var ids = jobIds.Where(x => x != null).Distinct().ToList();
            if (ids.Count == 0) return new Dictionary<string, Origin>();
            var context = database.Context;
            var rows = await context.Connection.QueryAsync<Origin>(new CommandDefinition(Sql, new { Ids = ids },
                context.Transaction, commandTimeout: 5, commandType: CommandType.Text));
            return rows.GroupBy(x => x.JobId).ToDictionary(g => g.Key, g => g.OrderBy(x => x.Archived).First());
        }
    }
}
