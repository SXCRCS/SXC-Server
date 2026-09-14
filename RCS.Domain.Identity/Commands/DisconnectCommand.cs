using FluentValidation;

namespace Kean.Domain.Identity.Commands
{
    /// <summary>
    /// 断线命令
    /// </summary>
    public class DisconnectCommand : CommandValidator<DisconnectCommand>, ICommand
    {
        /// <summary>
        /// 令牌
        /// </summary>
        public string Token { get; set; }

        /// <summary>
        /// 连接码
        /// </summary>
        public string Id { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Token).NotEmpty().WithMessage(ErrorEnum.令牌不允许空);
            RuleFor(r => r.Id).NotEmpty().WithMessage(ErrorEnum.连接码不允许空);
        }
    }
}
