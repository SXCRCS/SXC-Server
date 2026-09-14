using FluentValidation;
using System.Collections.Generic;

namespace Kean.Domain.Basic.Commands
{
    /// <summary>
    /// 修改用户命令
    /// </summary>
    public class ModifyUserCommand : CommandValidator<ModifyUserCommand>, ICommand
    {
        /// <summary>
        /// 标识
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// 名称
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// 账号
        /// </summary>
        public string Account { get; set; }

        /// <summary>
        /// 角色
        /// </summary>
        public IEnumerable<int> Role { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Id).NotEmpty().WithMessage(ErrorEnum.标识不允许空);
            RuleFor(r => r.Name).NotEmpty().WithMessage(ErrorEnum.名称不允许空);
            RuleFor(r => r.Account).NotEmpty().WithMessage(ErrorEnum.账号不允许空);
        }
    }
}
