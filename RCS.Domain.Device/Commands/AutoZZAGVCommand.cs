using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// AGV给电气传值
    /// Update KUn 4.0
    /// </summary>
    public class AutoZZAGVCommand : CommandValidator<AutoZZAGVCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public int Device { get; set; }

        /// <summary>
        /// 可用性
        /// </summary>
        public int PLCValue { get; set; }

        public bool Res { get; set; }
        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Device).NotEmpty().WithMessage(ErrorEnum.设备不允许空);
        }
    }
}
