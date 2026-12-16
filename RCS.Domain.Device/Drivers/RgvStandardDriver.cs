using System;

namespace Kean.Domain.Device.Drivers
{
    /// <summary>
    /// shk：标准单工位轨道穿梭车驱动（11001、31001）。
    /// T_DEVICE_MAIN：DEVICE_TYPE = Rgv，DEVICE_DRIVER = RgvStandardDriver，参数见 RgvAbstractDriver。
    /// </summary>
    public class RgvStandardDriver(IServiceProvider serviceProvider) : RgvAbstractDriver(serviceProvider)
    {
    }
}
