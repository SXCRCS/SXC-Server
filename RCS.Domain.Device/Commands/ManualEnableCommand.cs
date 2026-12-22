using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动启停命令
    /// </summary>
    public class ManualEnableCommand : CommandValidator<ManualEnableCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// 可用性
        /// </summary>
        public bool Enabled { get; set; }

        /// <summary>
        /// 操作人账号（写入路径变化记录）
        /// </summary>
        public string Operator { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Device).NotEmpty().WithMessage(ErrorEnum.设备不允许空);
        }
    }
}
