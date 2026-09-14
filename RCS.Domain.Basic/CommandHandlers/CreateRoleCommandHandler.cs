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
    /// 创建角色命令处理程序
    /// </summary>
    public sealed class CreateRoleCommandHandler(
        IMapper mapper,                 // 模型映射
        ICommandBus commandBus,         // 命令总线
        IRoleRepository roleRepository  // 角色仓库
    ) : CommandHandler<CreateRoleCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(CreateRoleCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                if (await roleRepository.IsExist(command.Name, null))
                {
                    await commandBus.Notify(nameof(command.Name), ErrorEnum.角色名重复, command.Name, nameof(ErrorCode.Conflict),
                        cancellationToken: cancellationToken);
                    return;
                }
                Output(nameof(command.Id), await roleRepository.Create(mapper.Map<Role>(command)));
                await commandBus.Trigger(mapper.Map<CreateRoleSuccessEvent>(command), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
