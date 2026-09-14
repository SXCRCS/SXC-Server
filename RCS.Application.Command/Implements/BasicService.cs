using AutoMapper;
using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Basic.Commands;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// 基础信息命令服务实现
    /// </summary>
    public sealed class BasicService(
        IMapper mapper,             // 模型映射
        ICommandBus commandBus,     // 命令总线
        INotification notification  // 总线通知
    ) : IBasicService
    {
        /*
         * 实现 Kean.Application.Command.Interfaces.IBasicService.CreateRole 方法
         */
        public async Task<(int Id, Failure Failure)> CreateRole(Role role)
        {
            var command = mapper.Map<CreateRoleCommand>(role);
            await commandBus.Execute(command);
            return (command.Id, notification.FirstOrDefault());
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IBasicService.ModifyRole 方法
         */
        public async Task<(bool Success, Failure Failure)> ModifyRole(Role role)
        {
            await commandBus.Execute(mapper.Map<ModifyRoleCommand>(role));
            var failure = notification.FirstOrDefault();
            return (failure == null, failure);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IBasicService.DeleteRole 方法
         */
        public async Task<IEnumerable<int>> DeleteRole(IEnumerable<int> id)
        {
            var command = new DeleteRoleCommand { Id = id };
            await commandBus.Execute(command);
            return command.Id;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IBasicService.SetRoleMenuPermission 方法
         */
        public async Task<(bool Success, Failure Failure)> SetRoleMenuPermission(int id, IEnumerable<int> permission)
        {
            await commandBus.Execute(new SetMenuPermissionCommand
            {
                Id = id,
                Permission = permission
            });
            var failure = notification.FirstOrDefault();
            return (failure == null, failure);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IBasicService.CreateUser 方法
         */
        public async Task<(int Id, Failure Failure)> CreateUser(User user)
        {
            var command = mapper.Map<CreateUserCommand>(user);
            await commandBus.Execute(command);
            return (command.Id, notification.FirstOrDefault());
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IBasicService.ModifyUser 方法
         */
        public async Task<(bool Success, Failure Failure)> ModifyUser(User user)
        {
            await commandBus.Execute(mapper.Map<ModifyUserCommand>(user));
            var failure = notification.FirstOrDefault();
            return (failure == null, failure);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IBasicService.DeleteUser 方法
         */
        public async Task<IEnumerable<int>> DeleteUser(IEnumerable<int> id)
        {
            var command = new DeleteUserCommand { Id = id };
            await commandBus.Execute(command);
            return command.Id;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IBasicService.ResetPassword 方法
         */
        public async Task<(bool Success, Failure Failure)> ResetPassword(int id)
        {
            await commandBus.Execute(new ResetPasswordCommand { Id = id });
            var failure = notification.FirstOrDefault();
            return (failure == null, failure);
        }
    }
}
