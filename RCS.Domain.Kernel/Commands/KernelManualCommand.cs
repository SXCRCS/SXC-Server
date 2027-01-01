using Kean.Domain.Kernel.Enums;
using Kean.Domain.Kernel.Models;
using Kean.Domain.Kernel.Runtime;
namespace Kean.Domain.Kernel.Commands
{
    /// <summary>
    /// 内核人工动作（用户 2026-12-09 确认按内核现有能力映射）：
    /// Disable 停用车 = 进维护；Enable 启用车 = 退出维护；Reset 复位 = 恢复请求（清待人工）+ 故障 / 维护车退出维护；
    /// CancelRoute 取消路线（车走完手上这段停下）；SelfRecover 自恢复（人工填回退距离）；
    /// QuarantineCell / ReleaseCell 隔离 / 解除格；RegisterPosition 人工登记位置；Move 人工移车（车号 + 目标格码，可跨层）；MoveToLayer 人工按层移车（车号 + 目标层，系统选停车格）；
    /// PickUp / DropOff 原地单步顶升取货 / 放下放货（仅空闲且无活动作业时经网关下发）；
    /// CancelJob 取消作业（复用 CancelJob）；ClearOrphan 清孤儿；PauseDispatch / ResumeDispatch 暂停 / 恢复派新作业（旧"一键禁用"）
    /// </summary>
    public enum KernelManualAction
    {
        Disable,
        Enable,
        Reset,
        CancelRoute,
        SelfRecover,
        QuarantineCell,
        ReleaseCell,
        RegisterPosition,
        /// <summary>一键登记：卡住的车按各自最近上报的格登记位置（人工维护、离线、正常作业的车跳过）</summary>
        RegisterAllPositions,
        Move,
        PickUp,
        DropOff,
        CancelJob,
        ClearOrphan,
        PauseDispatch,
        ResumeDispatch,
        SetCellGoods,
        /// <summary>人工按层移车（手动换层开关关）：车号 + 目标层（Layer），系统按层均衡的选点规则（LayerParking）在目标层选停车格后同 Move 提交。放末尾，不改已有动作的数值</summary>
        MoveToLayer,
        /// <summary>停用充电位（格码）：不再派车去该桩；正在去的车取消充电作业、由下一次充电评估重新选桩，已在桩上的车不受影响</summary>
        DisableCharger,
        /// <summary>启用充电位（格码）</summary>
        EnableCharger,
        /// <summary>停用提升机（Cell 填设备号）：不再派车去乘，还没开到提升机口的换一台；已经在口里、轿厢里的照常做完开出来</summary>
        DisableLift,
        /// <summary>启用提升机（Cell 填设备号）</summary>
        EnableLift,
        /// <summary>待人工的搬运作业（作业号 + 货在不在车上 Loaded）：重发，系统按停住的步骤接着做下一步或重做这一步</summary>
        ResendJob,
        /// <summary>待人工的搬运作业（作业号）：确认与车解绑</summary>
        UnbindJob,
        /// <summary>已解绑的待人工搬运作业（作业号）：重新绑定原来的车</summary>
        RebindJob,
        /// <summary>还没开始送的搬运作业（作业号 + 格码）：改终点</summary>
        ChangeEnd,
        /// <summary>去充电（车号）：系统选桩，充到 100%，中途不接任务</summary>
        GoCharge,
        /// <summary>结束充电（车号）：离开充电位；还在去的路上就取消。之后电量低于低电量线才自动去充</summary>
        EndCharge,
    }

    /// <summary>
    /// 内核人工命令（KernelController / 旧人工入口转调都走它）：只在内核以 Active 挂载时执行（Off / Shadow 拒绝）；每次执行（含被拒）写一条 wcs_user_op
    /// </summary>
    public sealed class KernelManualCommand : CommandValidator<KernelManualCommand>, ICommand
    {
        /// <summary>人工动作</summary>
        public KernelManualAction Action { get; set; }

        /// <summary>车号（车辆类动作必填）</summary>
        public int? Vehicle { get; set; }

        /// <summary>格码（隔离 / 解除 / 登记位置 / 移车目标，WCS_CELL.cell_code）；停用 / 启用提升机时是提升机设备号</summary>
        public string? Cell { get; set; }

        /// <summary>目标层号（MoveToLayer 必填）</summary>
        public int? Layer { get; set; }

        /// <summary>作业号（CancelJob）</summary>
        public string? JobId { get; set; }

        /// <summary>人工到现场确认的货物位置（ResendJob 必填）：true = 货在车上，false = 货不在车上</summary>
        public bool? Loaded { get; set; }

        /// <summary>UnbindJob 用：true = 车释放，单子放回待派、重新派车（只在停在取货这一步时可以）；false = 只解绑，单子留着等人完成或取消</summary>
        public bool Redispatch { get; set; }

        /// <summary>自恢复回退距离（毫米，SelfRecover 必填且 &gt; 0）</summary>
        public int? BackMm { get; set; }

        /// <summary>取消路线是否立即：车不支持急停，都是走完手上这段再停，这个值不起作用（接口字段，前端还在传）</summary>
        public bool Immediate { get; set; } = true;

        /// <summary>原因（写入 wcs_user_op 与内核告警）</summary>
        public string? Reason { get; set; }

        /// <summary>操作人（用户 id 或来源标识，如 legacy:禁用单车）</summary>
        public string Operator { get; set; } = "";

        /// <summary>是否已执行（被拒为 false）</summary>
        [Output]
        public bool Done { get; private set; }

        /// <summary>结果说明（成功说明或拒绝原因）</summary>
        [Output]
        public string? Message { get; private set; }

        /// <summary>本次操作号（wcs_user_op.operation_id）</summary>
        [Output]
        public Guid OperationId { get; private set; }

        /// <summary>验证项</summary>
        protected override void Validation()
        {
        }

        /// <summary>命令日志</summary>
        CommandLogger ICommand.Log() =>
            new(DomainParameter.LogEventId, "内核人工命令【{Action}】，车【{Vehicle}】，格【{Cell}】，层【{Layer}】，作业【{JobId}】，操作人【{Operator}】。",
                Action, Vehicle, Cell, Layer, JobId, Operator);
    }
}
