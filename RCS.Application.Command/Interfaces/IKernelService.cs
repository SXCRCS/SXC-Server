using System.Threading;
using System.Threading.Tasks;

namespace Kean.Application.Command.Interfaces
{
    /// <summary>
    /// shk：内核命令服务（E-1：启停；E-4 补人工命令）；作用逻辑：宿主后台与控制器只经它发命令，不直接碰内核对象【迁移方案§2.3.12 E-1】
    /// </summary>
    public interface IKernelService
    {
        /// <summary>
        /// shk：按 Kernel 配置启动内核；返回 (是否在运行, 未启动原因)。Off / 配置不支持 / 组装失败都不抛异常，只给原因
        /// </summary>
        Task<(bool Started, string Reason)> Start(CancellationToken cancellationToken = default);

        /// <summary>
        /// shk：停止内核（未启动时直接返回 false）
        /// </summary>
        Task<bool> Stop(CancellationToken cancellationToken = default);

        /// <summary>
        /// shk：内核人工命令（action 取 Disable / Enable / Reset / CancelRoute / SelfRecover / QuarantineCell / ReleaseCell / RegisterPosition / Move / CancelJob / ClearOrphan / PauseDispatch / ResumeDispatch）；
        /// shk：返回 (是否执行, 说明, 操作号)。只在内核 Active 时执行【迁移方案§2.3.12 E-4】
        /// </summary>
        Task<(bool Done, string Message, System.Guid OperationId)> Manual(string action, int? vehicle, string cell, string jobId, int? backMm, bool immediate, string reason, string operatorId);

        /// <summary>
        /// shk：内核状态（模式、链路是否在监听、车辆、活动作业、派车是否暂停、孤儿、最近告警、投影错误）【迁移方案§2.3.12 E-4】
        /// </summary>
        Domain.Kernel.KernelStatus Status();
    }
}
