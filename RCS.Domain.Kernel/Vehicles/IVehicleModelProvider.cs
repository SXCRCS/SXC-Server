using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Adapters;
using Kean.Domain.Kernel.Connections;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Vehicles;

/// <summary>
/// 车型提供者（端口）：内核不引用任何具体车型 / 协议。车型运动学（IVehicleAdapter）与帧编解码（IVehicleCodec）
/// 由设备适配层（RCS.Domain.Device，当前为 Galaxis 四向穿梭板）实现并在其 DependencyInjection 注册。
/// 2026-12-09 DDD 重构：原 Adapters/FourWay* 与 Vehicles/Galaxis/* 自内核迁出，内核启动组装与地图校验经本端口取车型。
/// </summary>
public interface IVehicleModelProvider
{
    /// <summary>车型适配：运动学、耗时、避让候选（无状态，可重复取）</summary>
    IVehicleAdapter CreateAdapter();

    /// <summary>
    /// 建帧编解码。map 为已发布地图；deviceNos 为链路提供者给出的"内核车号 → 车载设备号"（配置未写的车按它补齐）；
    /// seerByCell 为各全局格的实测坐标（地图上没有的格码已由调用方剔除）
    /// </summary>
    IVehicleCodec CreateCodec(SiteMap map, IReadOnlyDictionary<int, int> deviceNos, IReadOnlyDictionary<int, CellSeer> seerByCell);
}
