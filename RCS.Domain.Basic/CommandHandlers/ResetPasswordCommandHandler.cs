using AutoMapper;
using Kean.Domain.Basic.Commands;
using Kean.Domain.Basic.Events;
using Kean.Domain.Basic.Repositories;
using Kean.Domain.Shared;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Basic.CommandHandlers
{
    /// <summary>
    /// 重置密码命令处理程序
    /// </summary>
    public sealed class ResetPasswordCommandHandler(
        IMapper mapper,                     // 模型映射
        ICommandBus commandBus,             // 命令总线
        IUserRepository userRepository,     // 用户仓库
        IIdentityService identityService    // 身份域共享服务
    ) : CommandHandler<ResetPasswordCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ResetPasswordCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                if (!await userRepository.IsExist(command.Id))
                {
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.用户不存在, command.Id, nameof(ErrorCode.Gone),
                        cancellationToken: cancellationToken);
                    return;
                }
                await userRepository.ResetPassword(command.Id, s => identityService.EncodePassword(s));
                await commandBus.Trigger(mapper.Map<ResetPasswordSuccessEvent>(command), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
