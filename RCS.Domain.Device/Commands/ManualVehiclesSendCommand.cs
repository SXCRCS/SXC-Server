using FluentValidation;
using Kean.Domain.Device.Enums;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动创建/重发命令
    /// </summary>
    public class ManualVehiclesSendCommand : CommandValidator<ManualVehiclesSendCommand>, ICommand
    {
        /// <summary>
        /// 标识
        /// </summary>
        public long Id { get; set; }

        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// 指令类型
        /// </summary>
        public InstructionType Type { get; set; }

        /// <summary>
        /// 目标设备
        /// </summary>
        public string Forward { get; set; }

        /// <summary>
        /// 起点坐标
        /// </summary>
        public string OriginalCoordinate { get; set; }

        /// <summary>
        /// 终点坐标
        /// </summary>
        public string DestinationCoordinate { get; set; }

        /// <summary>
        /// 指令参数
        /// </summary>
        public string Parameters { get; set; }

        /// <summary>
        /// 当前任务步骤
        /// </summary>
        public int status { get; set; }



        public int taskKind { get; set; }

        /// <summary>
        /// 载具条码
        /// </summary>
        public string Barcode { get; set; }

        /// <summary>
        /// 操作人账号（写进内核人工操作记录）
        /// </summary>
        public string Operator { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Device).NotEmpty().When(r => r.Id == null || r.Id == 0).WithMessage(ErrorEnum.设备不允许空);
            //RuleFor(r => r.Type).NotEmpty().When(r => r.Id == 0).WithMessage(ErrorEnum.指令类型不允许空);
        }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Id == null ?
                new(DomainParameter.LogEventId, "发送自定义指令，设备【{Device}】，参数【{Parameters}】。", Device, Parameters) :
                Id == 0 ?
                    new(DomainParameter.LogEventId, "手动创建指令，设备【{Device}】，命令【{Type}】。", Device, Type) :
                    new(DomainParameter.LogEventId, "手动重发指令，指令【{Id}】，设备【{Device}】，命令【{Type}】。", Id, Device, Type);
    }
}
