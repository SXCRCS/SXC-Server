using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 接收 TCP 设备数据命令
    /// </summary>
    public class AutoReceiveTcpCommand : CommandValidator<AutoReceiveTcpCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// 数据（一整帧，帧头、长度、CRC、帧尾已由连接校验）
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
            new(DomainParameter.LogEventId, "接收 TCP 设备【{Device}】的数据【{Data}】。", Device, Data == null ? null : string.Join(',', Data));
    }
}
