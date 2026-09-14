using AutoMapper;
using Kean.Domain.Basic.Commands;
using Kean.Domain.Basic.Events;
using Kean.Domain.Basic.Models;
using Kean.Domain.Basic.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Basic.CommandHandlers
{
    /// <summary>
    /// 修改用户命令处理程序
    /// </summary>
    public sealed class ModifyUserCommandHandler(
        IMapper mapper,                 // 模型映射
        ICommandBus commandBus,         // 命令总线
        IUserRepository userRepository  // 用户仓库
    ) : CommandHandler<ModifyUserCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ModifyUserCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                if (!await userRepository.IsExist(command.Id))
                {
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.用户不存在, command.Id, nameof(ErrorCode.Gone),
                        cancellationToken: cancellationToken);
                    return;
                }
                if (await userRepository.IsNameExist(command.Name, command.Id))
                {
                    await commandBus.Notify(nameof(command.Name), ErrorEnum.用户名重复, command.Name, nameof(ErrorCode.Conflict),
                        cancellationToken: cancellationToken);
                    return;
                }
                if (await userRepository.IsAccountExist(command.Account, command.Id))
                {
                    await commandBus.Notify(nameof(command.Account), ErrorEnum.用户账号重复, command.Account, nameof(ErrorCode.Conflict),
                        cancellationToken: cancellationToken);
                    return;
                }
                await userRepository.Modify(mapper.Map<User>(command));
                await commandBus.Trigger(mapper.Map<ModifyUserSuccessEvent>(command), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
