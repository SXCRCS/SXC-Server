using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 接收数据命令
    /// </summary>
    public class AutoReceiveFourCommand : CommandValidator<AutoReceiveFourCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// 数据
        /// </summary>
        public byte[] Data { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Device).NotEmpty().WithMessage(ErrorEnum.设备不允许空);
        }

        /// <summary>
        /// 确认
        /// </summary>
        [Output]
        public byte[] Acknowledgment { get; private set; }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            new(DomainParameter.LogEventId, "接收下位设备【{Device}】的数据【{Data}】。", Device, Data == null ? null : string.Join(',', Data));
    }
}

