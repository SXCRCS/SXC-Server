using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 人工置位 / 清除站台逻辑有货命令：只改 WCS_CELL 的标记，不写 PLC
    /// </summary>
    public class ManualLogicGoodsCommand : CommandValidator<ManualLogicGoodsCommand>, ICommand
    {
        /// <summary>
        /// 设备
        /// </summary>
        public string Device { get; set; }

        /// <summary>
        /// true = 置位，false = 清除
        /// </summary>
        public bool HasGoods { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Device).NotEmpty().WithMessage(ErrorEnum.设备不允许空);
        }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            new(DomainParameter.LogEventId, "人工改逻辑有货，设备【{Device}】，有货【{HasGoods}】。", Device, HasGoods);
    }
}
