using Kean.Domain.Device.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Domain.Device.Strategies
{
    /// <summary>
    /// 路径策略上下文
    /// </summary>
    public sealed class RouteContext<T>(IServiceProvider serviceProvider) 
        where T : RouteStrategy
    {
        /// <summary>
        /// 反射实例化  老咕噜棒子  KKK
        /// </summary>
        private readonly T _strategy = Activator.CreateInstance(typeof(T),
            [.. typeof(T).GetConstructors().First().GetParameters().Select(p => p.ParameterType == typeof(IServiceProvider) ? serviceProvider : serviceProvider.GetService(p.ParameterType))]) as T; // 策略实例

        /// <summary>
        /// 寻找路径
        /// </summary>
        /// <param name="original">起始位置</param>
        /// <param name="destination">目标位置</param>
        /// <returns>路径</returns>
        public Task<IEnumerable<Route>> FindRoutes(string original, string destination) =>
            _strategy.FindRoutes(original, destination);
    }
}
