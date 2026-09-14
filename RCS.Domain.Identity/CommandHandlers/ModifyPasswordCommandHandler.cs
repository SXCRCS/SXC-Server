using AutoMapper;
using Kean.Domain.Identity.Commands;
using Kean.Domain.Identity.Events;
using Kean.Domain.Identity.Models;
using Kean.Domain.Identity.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Identity.CommandHandlers
{
    /// <summary>
    /// 修改密码命令处理程序
    /// </summary>
    public sealed class ModifyPasswordCommandHandler(
        IMapper mapper,                 // 模型映射
        ICommandBus commandBus,         // 命令总线
        IUserRepository userRepository  // 用户仓库
    ) : CommandHandler<ModifyPasswordCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ModifyPasswordCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                if (await userRepository.VerifyPassword(command.Id, new Password(command.Current)))
                {
                    if (await userRepository.ModifyPassword(command.Id, new Password(command.Replacement)))
                    {
                        await commandBus.Trigger(mapper.Map<ModifyPasswordSuccessEvent>(command), cancellationToken);
                    }
                    else
                    {
                        await commandBus.Notify(nameof(command.Replacement), ErrorEnum.新密码格式不正确, command.Replacement,
                            cancellationToken: cancellationToken);
                    }
                }
                else
                {
                    await commandBus.Notify(nameof(command.Current), ErrorEnum.当前密码不正确, command.Current,
                        cancellationToken: cancellationToken);
                }
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
