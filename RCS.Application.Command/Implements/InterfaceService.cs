using AutoMapper;
using Kean.Application.Command.Interfaces;
using Kean.Application.Command.ViewModels;
using Kean.Domain;
using Kean.Domain.Interface;
using Kean.Domain.Interface.Commands;
using Kean.Domain.Interface.Enums;
using Microsoft.Extensions.Logging;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace Kean.Application.Command.Implements
{
    /// <summary>
    /// 接口命令服务实现
    /// </summary>
    public sealed class InterfaceService(
        IMapper mapper,             // 模型映射
        ICommandBus commandBus,     // 命令总线
        INotification notification, // 总线通知
        ILogger<InterfaceService> logger    // 日志
    ) : IInterfaceService
    {
        /// <summary>
        /// 执行接口命令：出错已整笔撤销，原因写日志，对外统一回“失败”
        /// </summary>
        private async Task<Failure> Execute(ICommand command)
        {
            try
            {
                await commandBus.Execute(command);
                return notification.FirstOrDefault();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "接口命令 {Command} 出错，已撤销。", command.GetType().Name);
                return new Failure
                {
                    ErrorMessage = ErrorEnum.调用WMS接口失败,
                    PropertyName = nameof(Exception),
                    AttemptedValue = ex.GetBaseException().Message
                };
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.InterfaceService.Input 方法
         * Update KUn 3.0  接收外部传入的消息  别人发给你数据 → 你处理
         */
        public async Task<(object Response, Failure Failure)> Input(string scope, string function, string unique, string message, object data, bool async, int? timeout = null)
        {
            if (async)
            {
                return (null, await Execute(new AsyncInputCommand
                {
                    State = AsyncState.Initializing,
                    Scope = scope,
                    Function = function,
                    Unique = unique,
                    Data = data,
                    Message = message,
                    Timestamp = DateTime.Now,
                    Timeout = timeout
                }));
            }
            else
            {
                var command = new SyncInputCommand
                {
                    Scope = scope,
                    Function = function,
                    Unique = unique,
                    Data = data,
                    Message = message,
                    Timestamp = DateTime.Now
                };
                var failure = await Execute(command);
                return (failure == null ? command.Response : null, failure);
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.InterfaceService.Output 方法
         * Update KUn 3.0  向外部发送消息  你发给别人数据 → 推出去
         */
        public async Task<(object Response, Failure Failure)> Output(string scope, string function, string unique, string message, object data, bool async, int? timeout = null)
        {
            if (async)
            {
                return (null, await Execute(new AsyncOutputCommand
                {
                    State = AsyncState.Initializing,
                    Scope = scope,
                    Function = function,
                    Unique = unique,
                    Data = data,
                    Message = message,
                    Timestamp = DateTime.Now,
                    Timeout = timeout
                }));
            }
            else
            {
                var command = new SyncOutputCommand
                {
                    Scope = scope,
                    Function = function,
                    Unique = unique,
                    Data = data,
                    Message = message,
                    Timestamp = DateTime.Now
                };
                var failure = await Execute(command);
                return (failure == null ? command.Response : null, failure);
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.InterfaceService.AsyncInputs 方法
         * Update KUn 3.0 后台批量处理 异步 
         */
        public async System.Threading.Tasks.Task AsyncInputs(string scope = null, string function = null)
        {
            var command = new AsyncInputCommand
            {
                State = AsyncState.Loading,
                Scope = scope,
                Function = function
            };
            await commandBus.Execute(command);
            if (command.Queue.Any())
            {
                foreach (var item in command.Queue)
                {
                    var input = mapper.Map<AsyncInputCommand>(item);
                    input.State = AsyncState.Executing;
                    if (await Execute(input) is { } failure)
                    {
                        (input.Result, input.Remark) = (false, failure.ErrorMessage);
                    }
                    notification.Clear();
                    input.State = AsyncState.Executed;
                    await Execute(input);
                    notification.Clear();
                }
            }
        }

        /*
         * 实现 Kean.Application.Command.Interfaces.InterfaceService.AsyncOutputs 方法
         * Update KUn 3.0 后台批量处理 异步 
         */
        public async System.Threading.Tasks.Task AsyncOutputs(string scope = null, string function = null)
        {
            var command = new AsyncOutputCommand
            {
                State = AsyncState.Loading,
                Scope = scope,
                Function = function
            };
            await commandBus.Execute(command);
            if (command.Queue.Any())
            {
                foreach (var item in command.Queue)
                {
                    var output = mapper.Map<AsyncOutputCommand>(item);
                    output.State = AsyncState.Executing;
                    if (await Execute(output) is { } failure)
                    {
                        (output.Result, output.Remark) = (false, failure.ErrorMessage);
                    }
                    notification.Clear();
                    output.State = AsyncState.Executed;
                    await Execute(output);
                    notification.Clear();
                }
            }
        }
    }
}
