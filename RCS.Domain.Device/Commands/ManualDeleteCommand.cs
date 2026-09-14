using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动删除命令
    /// </summary>
    public class ManualDeleteCommand : CommandValidator<ManualDeleteCommand>, ICommand
    {
        /// <summary>
        /// 标识
        /// </summary>
        public int Id { get; set; }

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
