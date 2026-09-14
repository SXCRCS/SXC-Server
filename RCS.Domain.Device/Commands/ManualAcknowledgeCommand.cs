using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动确认命令
    /// </summary>
    public class ManualAcknowledgeCommand : CommandValidator<ManualAcknowledgeCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Device).NotEmpty().WithMessage(ErrorEnum.设备不允许空);
        }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            new(DomainParameter.LogEventId, "手动确认操作，设备【{Device}】。", Device);
    }
}
