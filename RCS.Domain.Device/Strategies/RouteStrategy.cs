using Kean.Domain.Device.Models;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Strategies
{
    /// <summary>
    /// 路径策略
    /// </summary>
    public abstract class RouteStrategy
    {
        /// <summary>
        /// 寻找路径
        /// </summary>
        /// <param name="original">起始位置</param>
        /// <param name="destination">目标位置</param>
        /// <returns>路径</returns>
        public abstract Task<IEnumerable<Route>> FindRoutes(string original, string destination);
    }
}
