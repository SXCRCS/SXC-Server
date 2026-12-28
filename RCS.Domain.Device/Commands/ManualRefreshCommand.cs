using FluentValidation;
using Kean.Domain.Device.Connections;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动刷新命令
    /// </summary>
    public class ManualRefreshCommand : CommandValidator<ManualRefreshCommand>, ICommand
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
        /// 要写给下位机的应答（设备报完成等时才有），提交以后再写
        /// </summary>
        [Output]
        public byte[] Acknowledgment { get; private set; }

        /// <summary>
        /// 设备连接
        /// </summary>
        [Output]
        public IDeviceConnection DeviceConnection { get; private set; }
    }
}
