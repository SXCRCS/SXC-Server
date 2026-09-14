using AutoMapper;
using Kean.Domain.Basic.Commands;
using Kean.Domain.Basic.Events;
using Kean.Domain.Basic.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Basic.CommandHandlers
{
    /// <summary>
    /// 设置角色菜单权限命令处理程序
    /// </summary>
    public sealed class SetMenuPermissionCommandHandler(
        IMapper mapper,                 // 模型映射
        ICommandBus commandBus,         // 命令总线
        IRoleRepository roleRepository  // 角色仓库
    ) : CommandHandler<SetMenuPermissionCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(SetMenuPermissionCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                if (!await roleRepository.IsExist(command.Id))
                {
                    await commandBus.Notify(nameof(command.Id), ErrorEnum.角色不存在, command.Id, nameof(ErrorCode.Gone),
                        cancellationToken: cancellationToken);
                    return;
                }
                await roleRepository.SetMenuPermission(command.Id, command.Permission);
                await commandBus.Trigger(mapper.Map<SetMenuPermissionSuccessEvent>(command), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
