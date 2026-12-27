using Kean.Application.Command.ViewModels;
using System;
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
        /// shk：按 Kernel 配置启动内核；返回 (是否在运行, 说明, 失败通知)。Off / 配置不支持 / 组装失败通过 Failure 返回错误码
        /// </summary>
        Task<(bool Started, string Reason, Failure Failure)> Start(CancellationToken cancellationToken = default);

        /// <summary>
        /// shk：停止内核（未启动时通过 Failure 返回错误码）
        /// </summary>
        Task<(bool Stopped, Failure Failure)> Stop(CancellationToken cancellationToken = default);

        /// <summary>
        /// 把已结束的设备任务、作业、行走请求、作业状态消息、内核审计迁入各自的历史表，写库回执等不留历史的到期删除（定时作业调用）
        /// </summary>
        Task ArchiveFinished(CancellationToken cancellationToken = default);

        /// <summary>
        /// 永久删除超过 Kernel:HistoryKeepDays 天的内核历史（定时作业每天调用一次）；0 = 不清
        /// </summary>
        Task DeleteHistory(CancellationToken cancellationToken = default);

        /// <summary>
        /// shk：内核人工命令（action 取 Disable / Enable / Reset / CancelRoute / SelfRecover / QuarantineCell / ReleaseCell / RegisterPosition / RegisterAllPositions / Move / CancelJob / ClearOrphan / PauseDispatch / ResumeDispatch / ResendJob / UnbindJob / RebindJob / ChangeEnd / GoCharge / EndCharge）；
        /// shk：返回 (是否执行, 说明, 操作号, 失败通知)。只在内核 Active 时执行【迁移方案§2.3.12 E-4】
        /// </summary>
        Task<(bool Done, string Message, Guid OperationId, Failure Failure)> Manual(string action, int? vehicle, string cell, string jobId, int? backMm, bool immediate, string reason, string operatorId, bool? loaded = null, bool redispatch = false, int? layer = null);

        /// <summary>
        /// shk：内核状态（模式、链路是否在监听、车辆、活动作业、派车是否暂停、孤儿、最近告警、投影错误）【迁移方案§2.3.12 E-4】
        /// </summary>
        Task<Domain.Kernel.KernelStatus> Status();

        /// <summary>读取当前楼层的路线与阻挡，内核未启动时返回空值。</summary>
        Task<Domain.Kernel.KernelFloorTraffic> FloorTraffic(int layer);
    }
}
