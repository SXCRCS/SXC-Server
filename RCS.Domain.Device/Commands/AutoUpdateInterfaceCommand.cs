using FluentValidation;
using Kean.Domain.Device.Enums;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    ///AutoUpdateInterfaceCommand  接口更新终点位置
    /// </summary>
    public class AutoUpdateInterfaceCommand : CommandValidator<AutoUpdateInterfaceCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public int ID { get; set; }
        public int GroupId { get; set; }


        public string strEnd { get; set; }

        /// <summary>
        /// 可用性
        /// </summary>
        public InstructionState send { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.strEnd).NotEmpty().WithMessage(ErrorEnum.设备不允许空);
        }
        public bool res { get; set; }
    }
}
