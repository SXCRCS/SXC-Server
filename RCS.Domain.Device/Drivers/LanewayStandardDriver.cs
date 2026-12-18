using System;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 标准巷道驱动
    /// shk：原来去提升机时追加提升机指令，提升机已不走旧任务路径，去掉。
    /// </summary>
    /// {
    ///     "layer": 1  层
    /// }
    public class LanewayStandardDriver(IServiceProvider serviceProvider) : LanewayAbstractDriver
    {
    }
}
