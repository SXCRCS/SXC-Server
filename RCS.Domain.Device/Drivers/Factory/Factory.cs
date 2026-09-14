using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 驱动程序工厂
    /// </summary>
    public static class Factory
    {
        /// <summary>
        /// 获取驱动类型
        /// </summary>
        /// <param name="driverName">驱动名称</param>
        /// <returns>驱动类型</returns>
        public static Type LoadDriverType(string driverName) =>
            Assembly.GetExecutingAssembly().GetType($"{typeof(IDriver).Namespace}.{driverName}");

        /// <summary>
        /// 创建驱动实例
        /// ..是C#10的 .ToArray()
        /// 取出第一个默认无参的构造函数
        /// IServiceProvider  你理解他是免费JD  你要啥他给你啥 仓库里啥都有 不需要你去放货
        /// </summary>
        /// <param name="driverType">驱动类型</param>
        /// <param name="serviceProvider">服务供应商</param>
        /// <returns>驱动实例</returns>
        public static IDriver CreateDriverInstance(Type driverType, IServiceProvider serviceProvider) =>
            Activator.CreateInstance(driverType,
                [.. driverType.GetConstructors().First().GetParameters().Select(p => p.ParameterType == typeof(IServiceProvider) ? serviceProvider : serviceProvider.GetService(p.ParameterType))]) as IDriver;


        /// <summary>
        /// 创建驱动实例（自动从DI容器获取构造函数参数）
        /// 为了让老咕噜棒子更好理解  这是对上面代码得翻译
        /// </summary>
        //public static IDriver CreateDriverInstance(Type driverType, IServiceProvider serviceProvider)
        //{
        //    // 1. 找到这个驱动类 的 第一个构造函数
        //    var constructor1 = driverType.GetConstructors();
        //    var constructor = driverType.GetConstructors().First();

        //    // 2. 获取构造函数里所有的参数
        //    var parameters = constructor.GetParameters();

        //    // 3. 遍历所有参数，从 IServiceProvider (DI容器) 里获取对应的值
        //    var parameterValues = new List<object>();

        //    foreach (var param in parameters)
        //    {
        //        Type paramType = param.ParameterType;

        //        if (paramType == typeof(IServiceProvider))
        //        {
        //            // 如果参数是 IServiceProvider 本身，直接传进去
        //            parameterValues.Add(serviceProvider);
        //        }
        //        else
        //        {
        //            // 否则从 DI 容器里拿对应的服务
        //            var service = serviceProvider.GetService(paramType);
        //            parameterValues.Add(service);
        //        }
        //    }

        //    // 4. 根据构造函数 + 自动获取的参数，创建实例
        //    object driverInstance = Activator.CreateInstance(driverType, parameterValues.ToArray());

        //    // 5. 转换成 IDriver 接口并返回
        //    return driverInstance as IDriver;
        //}


    }
}
