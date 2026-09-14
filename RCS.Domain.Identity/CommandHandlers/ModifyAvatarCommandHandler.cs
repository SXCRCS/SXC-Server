using Kean.Domain.Identity.Commands;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.CommandHandlers
{
    /// <summary>
    /// 修改头像命令处理程序
    /// </summary>
    public sealed class ModifyAvatarCommandHandler(
        ICommandBus commandBus,         // 命令总线
        IUserRepository userRepository  // 用户仓库
    ) : CommandHandler<ModifyAvatarCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ModifyAvatarCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                await userRepository.ModifyAvatar(command.Id, command.Avatar);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
