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
    /// 修改角色命令处理程序
    /// </summary>
    public sealed class ModifyRoleCommandHandler(
        IMapper mapper,                 // 模型映射
        ICommandBus commandBus,         // 命令总线
        IRoleRepository roleRepository  // 角色仓库
    ) : CommandHandler<ModifyRoleCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ModifyRoleCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                if (!await roleRepository.IsExist(command.Id))
                {
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.角色不存在, command.Id, nameof(ErrorCode.Gone),
                        cancellationToken: cancellationToken);
                    return;
                }
                if (await roleRepository.IsExist(command.Name, command.Id))
                {
                    await commandBus.Notify(nameof(command.Name), ErrorEnum.角色名重复, command.Name, nameof(ErrorCode.Conflict),
                        cancellationToken: cancellationToken);
                    return;
                }
                await roleRepository.Modify(mapper.Map<Role>(command));
                await commandBus.Trigger(mapper.Map<ModifyRoleSuccessEvent>(command), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
