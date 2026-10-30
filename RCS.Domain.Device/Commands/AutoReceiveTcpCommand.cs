using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 接收 TCP 设备数据命令
    /// </summary>
    /// <remarks>
    /// 只在设备状态（心跳序号除外）变化时执行；心跳应答和内存状态刷新已在连接的快路完成。
    /// </remarks>
    public class AutoReceiveTcpCommand : CommandValidator<AutoReceiveTcpCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// 数据（快路已解码，不含 ack）
        /// </summary>
        public Models.Data Data { get; set; }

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
            new(DomainParameter.LogEventId, "接收 TCP 设备【{Device}】的状态变化【{State}】。", Device, Data?.State);
    }
}
