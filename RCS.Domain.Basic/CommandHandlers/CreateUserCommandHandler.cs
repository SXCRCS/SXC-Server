using AutoMapper;
using Kean.Domain.Basic.Commands;
using Kean.Domain.Basic.Events;
using Kean.Domain.Basic.Models;
using Kean.Domain.Basic.Repositories;
using Kean.Domain.Shared;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Basic.CommandHandlers
{
    /// <summary>
    /// 创建用户命令处理程序
    /// </summary>
    public sealed class CreateUserCommandHandler(
        IMapper mapper,                     // 模型映射
        ICommandBus commandBus,             // 命令总线
        IUserRepository userRepository,     // 用户仓库
        IIdentityService identityService    // 身份域共享服务
    ) : CommandHandler<CreateUserCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(CreateUserCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                if (await userRepository.IsNameExist(command.Name, null))
                {
                    await commandBus.Notify(nameof(command.Name), ErrorEnum.用户名重复, command.Name, nameof(ErrorCode.Conflict),
                        cancellationToken: cancellationToken);
                    return;
                }
                if (await userRepository.IsAccountExist(command.Account, null))
                {
                    await commandBus.Notify(nameof(command.Account), ErrorEnum.用户账号重复, command.Account, nameof(ErrorCode.Conflict),
                        cancellationToken: cancellationToken);
                    return;
                }
                Output(nameof(command.Id), await userRepository.Create(mapper.Map<User>(command), s => identityService.EncodePassword(s)));
                await commandBus.Trigger(mapper.Map<CreateUserSuccessEvent>(command), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
