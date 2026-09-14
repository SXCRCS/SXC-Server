using Kean.Domain.App.Repositories;
using Kean.Domain.Shared;
using System.Threading.Tasks;

namespace Kean.Domain.App
{
    /// <summary>
    /// 共享服务
    /// </summary>
    public sealed class SharedService(
        IParamRepository paramRepository    // 参数仓库
    ) : IAppService
    {
        /*
         * 实现 Kean.Domain.Shared.IAppService.GetParam(string key) 方法
         */
        public Task<string> GetParam(string key) =>
            paramRepository.GetValue(key);
    }
}
