using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kean.Domain.Device
{
    /// <summary>
    /// 依赖注入
    /// </summary>
    public sealed class DependencyInjection
    {
        /// <summary>
        /// 初始化 Kean.Domain.Device.DependencyInjection 类的新实例
        /// </summary>
        /// <param name="services">服务描述符</param>
        public DependencyInjection(IServiceCollection services)
        {
            services.AddDomain();

            services.AddAutoMapper(typeof(AutoMapper));

            services.AddScoped<Shared.IDeviceService, SharedService>();


            //制作地图
            //  services.AddScoped<algorithmKUn.AStarAlgorithmMapp>();

            // 修改WMS IO_CONTROL 的状态   没用单例 Kevin 
           // services.AddScoped<States.ModifyStatus>();



            //1.算法的基本属性类
            services.AddScoped<algorithmKUn.CellCommon>();
            //2.主算法
            services.AddScoped<algorithmKUn.AStar>();

            // services.AddScoped<algorithmKUn.Algorithm>();

            //4.制作地图 存储当前运算的时时点属性的
            // services.AddScoped<algorithmKUn.AStarAlgorithmMapp>();

            //5.常用算法部分
            services.AddScoped<States.PLogicAlgorithm>();

            //6.避让部分代码
            //services.AddSingleton<States.BiRang>();
            services.AddScoped<States.BiRang>();
           

            //自动充电
            services.AddScoped<States.AutoBettey>();

            services.AddScoped<States.PreProcessing>();


            // 整个应用生命周期只创建一个实例
            services.AddSingleton<States.MDevice>();

            //单例
            services.AddSingleton<States.CommonOption>();



            //这个所有状态内存 必须实例化 为单例模式
            services.AddSingleton<States.CGetInfo>();

            // KingKUn 1.0 Step8：车辆热态 Store（Receive 单写；Schedule 门控只读）
            services.AddSingleton<States.VehicleRuntimeStore>();
            // KingKUn 1.0 Step8：占格统一入口（加/解锁 cell_code 升序，降死锁）
            // Scoped：内部依赖 ICellCommonRepository（随请求/UoW）；静态开关 UseSortedCellLease 跨实例同步
            services.AddScoped<States.CellLeaseService>();

            //guid
            services.AddSingleton<States.GuidS>();

            //找小黑屋货位的
            services.AddScoped<States.CheckABBA>();

            services.AddScoped<algorithmKUn.Algorithm>();

            // shk：内核车辆链路提供者（单例，只在 Kernel:Mode ≠ Off 时被 StartKernel 解析；Off 模式不建任何对象）【迁移方案§2.3.12 E-1】
            services.AddSingleton<Kernel.Vehicles.IVehicleLinkProvider, Connections.GalaxisVehicleLinkProvider>();

            // 内核车型提供者（Galaxis 四向穿梭板）：车型适配 + 帧编解码；Galaxis 参数由 Startup 按 Kernel:Galaxis 节绑定，未绑定时用默认值（2026-12-09 自内核迁入）
            services.TryAddSingleton(new Vehicles.Galaxis.GalaxisOptions());
            services.AddSingleton<Kernel.Vehicles.IVehicleModelProvider, Vehicles.GalaxisFourWayModelProvider>();
            // 提升机乘梯端口提供者（复用原提升机驱动与 OPC UA 连接）：只在 Kernel:Mode ≠ Off 时被 StartKernel 解析【TCP车辆链路补齐方案 L3】
            services.AddSingleton<Kernel.Vehicles.ILiftPortProvider, Connections.ElevatorLiftPortProvider>();

            // 前端监控推送适配器（由 Domain.Kernel 经 IKernelFrontendNotifier 调用，隔离 ISocketConnection）
            services.AddSingleton<Kernel.Connections.IKernelFrontendNotifier, Connections.KernelFrontendNotifier>();

        }
    }
}
