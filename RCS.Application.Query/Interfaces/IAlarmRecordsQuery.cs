using Kean.Application.Query.ViewModels;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

public interface IAlarmRecordsQuery
{
    Task<AlarmBatch> GetAsync(string site, string source, CancellationToken stop);
}
