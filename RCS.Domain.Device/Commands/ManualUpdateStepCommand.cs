using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    ///手动修改步骤
    /// </summary>
    public class ManualUpdateStepCommand : CommandValidator<ManualUpdateStepCommand>, ICommand
    {
        /// <summary>
        /// 标识
        /// </summary>
        public long Id { get; set; }

        public int status { get; set; }

        public int vehicles { get; set; }
        public int taskKind { get; set; }
        public bool Returnbool { get; set; }
        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Id).NotEmpty().WithMessage(ErrorEnum.标识不允许空);
        }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Id < 0 ?
            new(DomainParameter.LogEventId, "手动删除指令组，指令【{Id}】。", -Id) :
            new(DomainParameter.LogEventId, "手动删除指令，指令【{Id}】。", Id);
    }
}
