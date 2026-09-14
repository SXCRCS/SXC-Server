using FluentValidation;
using Kean.Domain.Device.Enums;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    ///AutoAGVInterfaceCommand  
    /// </summary>
    public class AutoAGVInterfaceCommand : CommandValidator<AutoAGVInterfaceCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public int value { get; set; }
        public int device { get; set; }


        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.device).NotEmpty().WithMessage(ErrorEnum.设备不允许空);
        }
        public bool res { get; set; }
    }
}
