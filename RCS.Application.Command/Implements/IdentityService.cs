using AutoMapper;
using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Identity.Commands;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// 身份命令服务实现
    /// </summary>
    public sealed class IdentityService(
        IMapper mapper,             // 模型映射
        ICommandBus commandBus,     // 命令总线
        INotification notification  // 总线通知
    ) : IIdentityService
    {
        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.Login 方法
         */
        public async System.Threading.Tasks.Task<string> Login(User user, string remoteIp, string userAgent)
        {
            var command = mapper.Map<LoginCommand>(user);
            command.RemoteIp = remoteIp;
            command.UserAgent = userAgent;
            await commandBus.Execute(command);
            return command.Token;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.Connect 方法
         */
        public async System.Threading.Tasks.Task Connect(string token, string id, Func<IEnumerable<string>, System.Threading.Tasks.Task> kickoutHandler)
        {
            var command = new ConnectCommand
            {
                Token = token,
                Id = id
            };
            await commandBus.Execute(command);
            command.Connection.KickoutHandler ??= e => kickoutHandler.Invoke(e).Wait();
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.Disconnect 方法
         */
        public async System.Threading.Tasks.Task Disconnect(string token, string id)
        {
            await commandBus.Execute(new DisconnectCommand
            {
                Token = token,
                Id = id
            });
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.Logout 方法
         */
        public async System.Threading.Tasks.Task Logout(string token, string reason)
        {
            await commandBus.Execute(new LogoutCommand
            {
                Token = token,
                Reason = reason
            });
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.Authenticate 方法
         */
        public async System.Threading.Tasks.Task<int?> Authenticate(string token)
        {
            var command = new AuthenticateCommand { Token = token };
            await commandBus.Execute(command);
            return command.Identity;
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.Navigate 方法
         */
        public async System.Threading.Tasks.Task<(IEnumerable<string> Permission, Failure Failure)> Navigate(string token, string url, params string[] ignore)
        {
            var command = new NavigateCommand
            {
                Token = token,
                Url = url,
                Ignore = ignore
            };
            await commandBus.Execute(command);
            var failure = notification.FirstOrDefault();
            return (command.Permission, failure);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.InitializePassword 方法
         */
        public async System.Threading.Tasks.Task<(bool Success, Failure Failure)> InitializePassword(Password password)
        {
            await commandBus.Execute(mapper.Map<InitializePasswordCommand>(password));
            var failure = notification.FirstOrDefault();
            return (failure == null, failure);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.ModifyPassword 方法
         */
        public async System.Threading.Tasks.Task<(bool Success, Failure Failure)> ModifyPassword(Password password)
        {
            await commandBus.Execute(mapper.Map<ModifyPasswordCommand>(password));
            var failure = notification.FirstOrDefault();
            return (failure == null, failure);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.ModifyAvatar 方法
         */
        public async System.Threading.Tasks.Task<(bool Success, Failure Failure)> ModifyAvatar(User user)
        {
            await commandBus.Execute(mapper.Map<ModifyAvatarCommand>(user));
            var failure = notification.FirstOrDefault();
            return (failure == null, failure);
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IIdentityService.Finalize 方法
         */
        public async System.Threading.Tasks.Task Finalize()
        {
            await commandBus.Execute(new FinalizeCommand());
        }
    }
}
