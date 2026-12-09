#nullable enable
using System.Collections.Generic;
using Kean.Domain.Device.Vehicles.FourWay;
using Kean.Domain.Device.Vehicles.Galaxis;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Vehicles;

namespace Kean.Domain.Device.Vehicles
{
    /// <summary>
    /// 内核车型端口的实现：Galaxis 协议的四向穿梭板。
    /// 车型耗时先用默认值，待现场标定（迁移方案 §2.3.9 C-6）；Galaxis 参数取自 Kernel:Galaxis 节（Startup 绑定）。
    /// 2026-12-09 DDD 重构自 StartKernelCommandHandler / SiteMapBuilder 中的 new FourWayModelAdapter / new GalaxisVehicleCodec 抽出，逻辑不变。
    /// </summary>
    public sealed class GalaxisFourWayModelProvider(GalaxisOptions options) : IVehicleModelProvider
    {
        /*
         * 实现 Kean.Domain.Kernel.Vehicles.IVehicleModelProvider.CreateAdapter 方法
         */
        public IVehicleAdapter CreateAdapter() => new FourWayModelAdapter();

        /*
         * 实现 Kean.Domain.Kernel.Vehicles.IVehicleModelProvider.CreateCodec 方法
         * 配置里没写车载设备号的车，用链路提供者按设备配置给出的号补齐（E-Q5）
         */
        public IVehicleCodec CreateCodec(SiteMap map, IReadOnlyDictionary<int, int> deviceNos, IReadOnlyDictionary<int, CellSeer> seerByCell)
        {
            foreach (var (rms, no) in deviceNos) options.DeviceNos.TryAdd(rms, no);
            return new GalaxisVehicleCodec(new GalaxisWireMap(map, options, seerByCell), options);
        }
    }
}
