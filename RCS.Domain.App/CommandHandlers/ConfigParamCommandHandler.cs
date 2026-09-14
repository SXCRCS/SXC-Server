using Kean.Domain.App.Commands;
using Kean.Domain.App.Repositories;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.App.CommandHandlers
{
    /// <summary>
    /// 配置系统参数命令处理程序
    /// </summary>
    public sealed class ConfigParamCommandHandler(
        ICommandBus commandBus,             // 命令总线
        IParamRepository paramRepository    // 参数仓库
    ) : CommandHandler<ConfigParamCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ConfigParamCommand command, CancellationToken cancellationToken)
        {
            if (command.ValidationResult.IsValid)
            {
                var validation = await paramRepository.GetValidation(command.Key);
                if (validation == null)
                {
                    await commandBus.Notify(nameof(command.Key), ErrorEnum.参数不允许操作, command.Key,
                        cancellationToken: cancellationToken);
                    return;
                }
                else if (validation != string.Empty)
                {
                    if (!new Regex(validation).IsMatch(command.Value))
                    {
                        await commandBus.Notify(nameof(command.Value), ErrorEnum.参数内容不正确, command.Value,
                            cancellationToken: cancellationToken);
                        return;
                    }
                }
                await paramRepository.SetValue(command.Key, command.Value);
            }
            else
            {
                await commandBus.Notify(command.ValidationResult,
                    cancellationToken: cancellationToken);
            }
        }
    }
}
