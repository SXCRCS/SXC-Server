using FluentValidation;

namespace Kean.Domain.Device.Commands
{
    /// <summary>
    /// 手动启停命令
    /// </summary>
    public class ManualEnableRouteCommand : CommandValidator<ManualEnableRouteCommand>, ICommand
    {
       /// <summary>
       /// routeID
       /// </summary>
        public int ID { get; set; }

        public int flag { get; set; }

        /// <summary>
        /// 可用性
        /// </summary>
        public string Enabled { get; set; }

        /// <summary>
        /// 操作人账号（写入路径变化记录）
        /// </summary>
        public string Operator { get; set; }

        /// <summary>
        /// 验证项
        /// </summary>
        protected override void Validation()
        {
            RuleFor(r => r.ID).NotEmpty().WithMessage(ErrorEnum.标识不允许空);
        }
    }
}
