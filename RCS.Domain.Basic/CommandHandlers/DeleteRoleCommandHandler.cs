using AutoMapper;
using Kean.Domain.Basic.Commands;
using Kean.Domain.Basic.Events;
using Kean.Domain.Basic.Repositories;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Basic.CommandHandlers
{
    /// <summary>
    /// 删除角色命令处理程序
    /// </summary>
    public sealed class DeleteRoleCommandHandler(
        IMapper mapper,                 // 模型映射
        ICommandBus commandBus,         // 命令总线
        IRoleRepository roleRepository  // 角色仓库
    ) : CommandHandler<DeleteRoleCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(DeleteRoleCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var result = new List<int>();
                foreach (var item in command.Id)
                {
                    await roleRepository.Delete(item);
                    result.Add(item);
                }
                command.Id = result;
                await commandBus.Trigger(mapper.Map<DeleteRoleSuccessEvent>(command), cancellationToken);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
