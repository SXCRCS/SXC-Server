using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 模式切换 Update KUn 4.0 
    /// </summary>
    public class StationModeCommand : CommandValidator<StationModeCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        ///模式
        /// </summary>
        public int Mode { get; set; }

        public string pointCode { get; set; }


        public int Number { get; set; }

        public bool res { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Device).NotEmpty().WithMessage(ErrorEnum.设备不允许空);
        }
    }
}
