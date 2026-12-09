using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 接收 TCP 设备数据命令
    /// </summary>
    /// <remarks>
    /// 每帧都执行（在该车的连接消费循环上，已完成解码、监控推送、内存刷新和心跳应答之后）：
    /// 每帧把状态推给调度内核（内核要数连续帧判停稳、按最后收帧时间判离线）；原业务只在 Changed 时处理。
    /// 连接断开时也执行一次，Data.State = Offline。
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
        /// 状态是否变化（心跳序号、报文序号除外）；离线恒为 true
        /// </summary>
        public bool Changed { get; set; }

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
        /// <remarks>每帧都执行，只有状态变化时才记命令日志，避免心跳刷屏</remarks>
        CommandLogger ICommand.Log() => Changed
            ? new(DomainParameter.LogEventId, "接收 TCP 设备【{Device}】的状态变化【{State}】。", Device, Data?.State)
            : null;
    }
}
