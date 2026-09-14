using Kean.Domain.Interface.Commands;
using Kean.Domain.Interface.Enums;
using Kean.Domain.Shared;
using System;
using System.Threading.Tasks;

namespace Kean.Domain.Interface
{
    /// <summary>
    /// 共享服务
    /// </summary>
    public class SharedService(
        ICommandBus commandBus  // 命令总线
    ) : IInterfaceService
    {
        /*
         * 实现 Kean.Domain.Shared.IInterfaceService.AsyncOutput 方法
         */
        public Task AsyncOutput(
            string scope,
            string function,
            string unique,
            string message,
            object data, 
            int? timeout = null) =>
            commandBus.Execute(new AsyncOutputCommand
            {
                State = AsyncState.Initializing,
                Scope = scope,
                Function = function,
                Unique = unique,
                Message = message,
                Data = data,
                Timestamp = DateTime.Now,
                Timeout = timeout
            });

        /*
         * 实现 Kean.Domain.Shared.IInterfaceService.SyncOutput 方法
         */
        public async Task<object> SyncOutput(
            string scope,
            string function,
            string unique,
            string message,
            object data)
        {
            var command = new SyncOutputCommand
            {
                Scope = scope,
                Function = function,
                Unique = unique,
                Message = message,
                Data = data,
                Timestamp = DateTime.Now
            };
            await commandBus.Execute(command);
            return command.Response;
        }
    }
}
