using Kean.Application.Command.Interfaces;
using Kean.Domain;
using Kean.Domain.App.Commands;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// 应用程序服务实现
    /// </summary>
    public sealed class AppService(
        ICommandBus commandBus,     // 命令总线
        INotification notification  // 总线通知
    ) : IAppService
    {
        /*
         * 实现 Kean.Application.Command.Interfaces.IAppService.InitParam 方法
         */
        public async Task InitParam()
        {
            await commandBus.Execute(new LoadParamCommand());
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IAppService.InitBlacklist 方法
         */
        public async Task InitBlacklist()
        {
            await commandBus.Execute(new LoadBlacklistCommand());
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IAppService.SetParam 方法
         */
        public async Task<ViewModels.Failure> SetParam(string key, string value)
        {
            await commandBus.Execute(new ConfigParamCommand
            {
                Key = key,
                Value = value
            });
            return notification.FirstOrDefault();
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.IAppService.WriteLog 方法
         */
        public async Task WriteLog(DateTime time, string message, int? identity, string ip, string request, string data)
        {
            await commandBus.Execute(new WriteLogCommand
            {
                Time = time,
                Message = message,
                Identity = identity,
                Ip = ip,
                Request = request,
                Data = data
            });
        }
    }
}
