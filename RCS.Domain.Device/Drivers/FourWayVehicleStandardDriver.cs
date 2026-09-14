using Kean.Domain.Device.CommandHandlers;
using Microsoft.Extensions.Logging;
using System;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// 标准堆垛机驱动
    /// </summary>
    public class FourWayVehicleStandardDriver : FourWayVehicleAbstractDriver
    {
        /*
         * 初始化 Kean.Domain.Device.Drivers.StackerStandardDriver 类的新实例
         */
        public FourWayVehicleStandardDriver(IServiceProvider serviceProvider, ILogger<AutoReceiveCommandHandler> logger)
            : base(serviceProvider, logger) { }
    }
}
