using FluentValidation;
using Kean.Domain.Device.Connections;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// TCP 设备连接命令（一个连接管理全部同类设备，如穿梭板）
    /// </summary>
    public class AutoConnectTcpCommand : CommandValidator<AutoConnectTcpCommand>, ICommand
    {
        /// <summary>
        /// 设备连接类型
        /// </summary>
        public string ConnectionType { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.ConnectionType).NotEmpty().WithMessage(ErrorEnum.连接不允许空);
        }

        /// <summary>
        /// 设备连接
        /// </summary>
        [Output]
        public IDeviceConnection DeviceConnection { get; private set; }
    }
}
