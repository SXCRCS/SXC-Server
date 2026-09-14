using FluentValidation;
using Kean.Domain.Device.Connections;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 设备/终端连接命令
    /// </summary>
    public class AutoConnectFourCommand : CommandValidator<AutoConnectFourCommand>, ICommand
    {
        /// <summary>
        /// 设备连接类型
        /// </summary>
        public string ConnectionType { get; set; }

        /// <summary>
        /// 终端连接 ID
        /// </summary>
        public string ConnectionId { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.ConnectionType).NotEmpty().When(r => r.ConnectionId == null).WithMessage(ErrorEnum.连接不允许空);
            RuleFor(r => r.ConnectionId).NotEmpty().When(r => r.ConnectionType == null).WithMessage(ErrorEnum.连接不允许空);
        }

        /// <summary>
        /// 设备连接
        /// </summary>
        [Output]
        public IDeviceConnection DeviceConnection { get; private set; }

        /// <summary>
        /// 终端连接
        /// </summary>
        [Output]
        public ISocketConnection SocketConnection { get; private set; }

        /// <summary>
        /// 确认内容
        /// </summary>
        [Output]
        public object Acknowledgement { get; private set; }
        /// <summary>
        /// 车号
        /// </summary>
        public string VehicalNo { get; set; }
    }
}
