using Kean.Domain.Device.Commands;
using Kean.Domain.Device.Repositories;
using System.Threading;
using System.Threading.Tasks;

namespace Kean.Domain.Device.CommandHandlers
{
    /// <summary>
    /// 人工置位 / 清除站台逻辑有货命令处理程序
    /// </summary>
    public sealed class ManualLogicGoodsCommandHandler(
        ICommandBus commandBus,                         // 命令总线
        ICellCommonRepository cellCommonRepository      // 货位仓库
    ) : CommandHandler<ManualLogicGoodsCommand>
    {
        /// <summary>
        /// 处理程序
        /// </summary>
        public override async Task Handle(ManualLogicGoodsCommand command, CancellationToken cancellationToken)
        {
            if (!command.ValidationResult.IsValid)
            {
                await commandBus.Notify(command.ValidationResult, cancellationToken: cancellationToken);
                return;
            }
            // 没有改到行：本来就是这个状态，或者这个设备没有对应的站台格
            if (!await cellCommonRepository.UpdateCellClearLogic(command.Device, command.HasGoods)
                && command.HasGoods && await cellCommonRepository.SelectCellByCellWMS(command.Device) == null)
            {
                await commandBus.Notify(nameof(command.Device), ErrorEnum.设备不存在, command.Device, cancellationToken: cancellationToken);
            }
        }
    }
}
