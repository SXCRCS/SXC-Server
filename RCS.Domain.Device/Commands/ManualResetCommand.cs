using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动复位命令
    /// </summary>
    public class ManualResetCommand : CommandValidator<ManualResetCommand>, ICommand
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
            new(DomainParameter.LogEventId, "手动复位操作，设备【{Device}】。", Device);
    }
}
