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
    public sealed class InitializePasswordCommandHandler(
        IMapper mapper,                 // 模型映射
        ICommandBus commandBus,         // 命令总线
        IUserRepository userRepository  // 用户仓库
    ) : CommandHandler<InitializePasswordCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(InitializePasswordCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                if (await userRepository.PasswordInitial(command.Id) == false)
                {
                    if (await userRepository.ModifyPassword(command.Id, new Password(command.Replacement)))
                    {
                        await commandBus.Trigger(mapper.Map<InitializePasswordSuccessEvent>(command), cancellationToken);
                    }
                    else
                    {
                        await commandBus.Notify(nameof(command.Replacement), ErrorEnum.密码格式不正确, command.Replacement, nameof(ErrorCode.Unprocessable), cancellationToken);
                    }
                }
                else
                {
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.密码已经初始化, command.Id, nameof(ErrorCode.MethodNotAllowed), cancellationToken);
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
