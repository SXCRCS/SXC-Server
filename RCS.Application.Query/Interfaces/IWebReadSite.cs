#nullable enable
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Query.Interfaces;

// 当前站点只取服务端绑定值，不能由查询参数指定。
public interface IWebReadSite
{
    Task VerifyAsync(string siteId, string? requiredArchive, CancellationToken stop);
}
