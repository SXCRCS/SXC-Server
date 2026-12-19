using Kean.Application.Query.ViewModels;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

public interface IAlarmRecordsQuery
{
    /// <summary>指定时段的全部报警明细（导出用，超过上限时标记截断）</summary>
    Task<AlarmBatch> ExportAsync(AlarmWindow window, string source, CancellationToken stop);

    Task<AlarmBatch> GetAsync(string site, string source, CancellationToken stop);
}
