using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动优先命令
    /// </summary>
    public class ManualPrioritizeCommand : CommandValidator<ManualPrioritizeCommand>, ICommand
    {
        /// <summary>
        /// 任务号
        /// </summary>
        public int Task { get; set; }

        /// <summary>
        /// WMS 的任务号
        /// </summary>
        public string WmsTask { get; set; }

        /// <summary>
        /// 优先级
        /// </summary>
        public int Priority { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Task).NotEmpty().WithMessage(ErrorEnum.任务号不允许空);
        }
    }
}
