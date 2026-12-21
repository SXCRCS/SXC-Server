using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动完成命令
    /// </summary>
    public class ManualCompleteCommand : CommandValidator<ManualCompleteCommand>, ICommand
    {
        /// <summary>
        /// 标识
        /// </summary>
        public int Id { get; set; }

        /// <summary>
        /// 完成人（记入四向车工单历史）
        /// </summary>
        public string Operator { get; set; }

        /// <summary>
        /// 控制单号（写操作日志用，0 = 没有关联控制单）
        /// </summary>
        [Output]
        public int Control { get; private set; }

        /// <summary>
        /// 托盘条码
        /// </summary>
        [Output]
        public string Barcode { get; private set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.Id).NotEmpty().WithMessage(ErrorEnum.标识不允许空);
        }

        /// <summary>
        /// 命令日志
        /// </summary>
        CommandLogger ICommand.Log() =>
            Id < 0 ?
            new(DomainParameter.LogEventId, "手动完成指令组，指令【{Id}】。", -Id) :
            new(DomainParameter.LogEventId, "手动完成指令，指令【{Id}】。", Id);
    }
}
